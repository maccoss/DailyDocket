using DailyDocket.Core.Jobs;
using Microsoft.Extensions.Logging;

namespace DailyDocket.Core.Mail;

/// <summary>
/// The sync's last step (SyncScheduler.AfterTriage): puts the need-reply label on threads the
/// Email tab says need a reply and takes it off those that no longer do (<see cref="NeedReplyLabels"/>).
/// Only after a mail pull that worked, so the tab's list is current.
/// </summary>
/// <remarks>
/// <para>
/// A change that keeps failing (the label was deleted in Gmail, a thread was deleted) would
/// otherwise cost a run at every sync on every computer, so after two failures in a row it waits:
/// an hour, then two, four and so on up to a day. The waits are kept in memory, per computer; a
/// restart tries everything again once, which is cheap.
/// </para>
/// <para>
/// Nothing in this step may stop syncing: any problem is logged and the step tried again at a
/// later sync.
/// </para>
/// </remarks>
public sealed class NeedReplyLabeler(
    Func<string> repositoryRoot,
    Func<string> labelId,
    Func<IEnumerable<(string ThreadId, string State)>> rows,
    Func<IEnumerable<string>, IReadOnlySet<string>> known,
    Func<string> model,
    Action<string> noteChange,
    Func<DateTimeOffset> clock,
    ILogger log)
{
    /// <summary>The longest a failing change waits before it is tried again.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromDays(1);

    private readonly Dictionary<string, (int Failures, DateTimeOffset RetryAfter)> _failed = new(StringComparer.Ordinal);
    private string? _refusedLabel;

    public async Task<IReadOnlyList<JobOutcome>> KeepAsync(IReadOnlyList<JobOutcome> outcomes, Func<JobPlan, Task<JobOutcome>> run)
    {
        if (!outcomes.Any(o => o.Job == JobPlans.Mail && o.Ok))
        {
            return [];
        }

        try
        {
            var label = labelId().Trim();
            if (label.Length > 0 && !NeedReplyLabels.IsUserLabel(label))
            {
                if (_refusedLabel != label)
                {
                    log.LogWarning(
                        "needReplyLabel in docket.yaml is {Label}, which is not one of your own Gmail labels; set it to a label id such as Label_12 (the Gmail connector's list_labels shows them). No label is kept until then",
                        label);
                    _refusedLabel = label;
                }

                return [];
            }

            var root = repositoryRoot();
            var labeled = NeedReplyLabels.Load(root);
            if (label.Length == 0 && labeled.Count == 0)
            {
                return [];
            }

            var now = clock();
            var changes = NeedReplyLabels.Plan(rows(), labeled, known, label, key => _failed.TryGetValue(key, out var f) && f.RetryAfter > now);
            if (changes.IsEmpty)
            {
                return [];
            }

            var outcome = await run(NeedReplyLabels.Run(changes, model())).ConfigureAwait(false);
            var applied = NeedReplyLabels.Applied(NeedReplyLabels.ReadCaptures(outcome.CaptureFolder), changes);
            foreach (var change in applied.Add)
            {
                NeedReplyLabels.Mark(root, change.ThreadId, change.LabelId);
            }

            foreach (var change in applied.Remove)
            {
                NeedReplyLabels.Unmark(root, change.ThreadId);
            }

            var failed = Remember(changes, applied, now);
            if (!applied.IsEmpty)
            {
                noteChange($"Need-reply label: {applied.Add.Count} added, {applied.Remove.Count} removed");
            }

            if (failed > 0)
            {
                log.LogWarning(
                    "Need-reply label: {Failed} of {Count} changes failed ({Detail}); a change that fails twice waits before it is tried again, up to a day",
                    failed, changes.Count, outcome.Ok ? "Gmail refused them" : outcome.Detail);
            }

            log.LogInformation(
                "Need-reply label: {Added} of {ToAdd} added, {Removed} of {ToRemove} removed",
                applied.Add.Count, changes.Add.Count, applied.Remove.Count, changes.Remove.Count);
            return [outcome];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Keeping the need-reply label failed; a later sync will try again");
            return [];
        }
    }

    /// <summary>Forgets the failures of changes that were made and counts those that were not; returns how many failed.</summary>
    private int Remember(LabelChanges planned, LabelChanges applied, DateTimeOffset now)
    {
        var made = applied.Add.Select(c => NeedReplyLabels.Key(true, c))
            .Concat(applied.Remove.Select(c => NeedReplyLabels.Key(false, c)))
            .ToHashSet(StringComparer.Ordinal);
        var failed = 0;
        foreach (var key in planned.Add.Select(c => NeedReplyLabels.Key(true, c)).Concat(planned.Remove.Select(c => NeedReplyLabels.Key(false, c))))
        {
            if (made.Contains(key))
            {
                _failed.Remove(key);
                continue;
            }

            failed++;
            var failures = _failed.TryGetValue(key, out var f) ? f.Failures + 1 : 1;
            _failed[key] = (failures, now + WaitAfter(failures));
        }

        return failed;
    }

    /// <summary>No wait after one failure (it may have been passing trouble); then an hour, doubling, up to <see cref="LongestWait"/>.</summary>
    public static TimeSpan WaitAfter(int failures) =>
        failures < 2 ? TimeSpan.Zero : TimeSpan.FromHours(Math.Min(Math.Pow(2, failures - 2), LongestWait.TotalHours));
}
