using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DailyDocket.Core.Capture;
using DailyDocket.Core.Jobs;

namespace DailyDocket.Core.Mail;

/// <summary>One label call: put <paramref name="LabelId"/> on, or take it off, one thread.</summary>
public sealed record LabelChange(string ThreadId, string LabelId);

/// <summary>Label calls to make in one run.</summary>
public sealed record LabelChanges(IReadOnlyList<LabelChange> Add, IReadOnlyList<LabelChange> Remove)
{
    public static readonly LabelChanges None = new([], []);

    public bool IsEmpty => Add.Count == 0 && Remove.Count == 0;

    public int Count => Add.Count + Remove.Count;
}

/// <summary>
/// Keeps a Gmail label (MailConfig.NeedReplyLabel, the red "Need Action/Reply" in Mike's UW Gmail)
/// on the threads the Email tab says he owes a reply, so they stand out in Gmail too. The label is
/// only added: the thread stays in the inbox and keeps its other labels. Once he replies, marks it
/// Handled, or Claude judges it needs no reply, the next sync takes the label off (December 2026,
/// Mike). <see cref="NeedReplyLabeler"/> runs it after each sync; this class holds the rules.
/// </summary>
/// <remarks>
/// <para>
/// Which threads carry the label is kept in the data repository (<c>labels/need-reply/</c>, one
/// small file per thread id naming the label), not read back from Gmail: a pull reads a thread
/// again only when something new arrives, so the cache would not see a label just added. Sharing
/// it through git also keeps four computers from each labeling the same threads. Only threads in
/// this set are ever unlabeled, so a label Mike puts on by hand in Gmail stays.
/// </para>
/// <para>
/// The changes are made by a writer run that sees thread ids and nothing else, with every call
/// claimed for the send guard (readers cannot send; senders cannot read). One run makes all of a
/// sync's changes, up to <see cref="MaxCallsPerRun"/>, rather than one outbox item and run per
/// thread: a first sync may have dozens to label.
/// </para>
/// </remarks>
public static partial class NeedReplyLabels
{
    public const string Job = "label";

    /// <summary>The most label changes one run makes; the rest wait for the next sync.</summary>
    public const int MaxCallsPerRun = 20;

    public const string LabelThread = ConnectorTools.Gmail + "label_thread";
    public const string UnlabelThread = ConnectorTools.Gmail + "unlabel_thread";

    private static readonly JsonSerializerOptions Literal = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string FolderIn(string repositoryRoot) => Path.Combine(repositoryRoot, "labels", "need-reply");

    /// <summary>
    /// The threads this app has labeled, on any computer, each with the label id it put on. A
    /// record that names no label (written before records named one) maps to "".
    /// </summary>
    public static IReadOnlyDictionary<string, string> Load(string repositoryRoot)
    {
        var labeled = new Dictionary<string, string>(StringComparer.Ordinal);
        var folder = FolderIn(repositoryRoot);
        if (!Directory.Exists(folder))
        {
            return labeled;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*.yaml"))
        {
            if (Path.GetFileNameWithoutExtension(file) is { } threadId && IsThreadId(threadId))
            {
                labeled[threadId] = LabelIn(File.ReadAllText(file));
            }
        }

        return labeled;
    }

    private static string LabelIn(string record)
    {
        foreach (var line in record.Split('\n'))
        {
            var text = line.Trim();
            if (text.StartsWith("label:", StringComparison.Ordinal))
            {
                var value = text["label:".Length..].Trim().Trim('"', '\'');
                return IsUserLabel(value) ? value : "";
            }
        }

        return "";
    }

    /// <summary>
    /// Records that <paramref name="threadId"/> carries <paramref name="labelId"/>. The file names
    /// only the label, never the machine or the time: two computers that label the same thread
    /// before either syncs write the same file, so git sees no conflict.
    /// </summary>
    public static void Mark(string repositoryRoot, string threadId, string labelId)
    {
        if (!IsThreadId(threadId) || !IsUserLabel(labelId))
        {
            return;
        }

        var folder = FolderIn(repositoryRoot);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, threadId + ".yaml"), $"label: {labelId}\n", new UTF8Encoding(false));
    }

    public static void Unmark(string repositoryRoot, string threadId)
    {
        if (!IsThreadId(threadId))
        {
            return;
        }

        var path = Path.Combine(FolderIn(repositoryRoot), threadId + ".yaml");
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>A Gmail thread id is hexadecimal; anything else never becomes a file name.</summary>
    public static bool IsThreadId(string id) => ThreadIdPattern().IsMatch(id);

    /// <summary>
    /// A label Mike made (<c>Label_</c> and a number). Gmail's system labels (INBOX, TRASH, SPAM,
    /// UNREAD and the rest) are refused: labeling with one moves or marks the thread, and taking
    /// INBOX off archives it, which Mike asked this never to do.
    /// </summary>
    public static bool IsUserLabel(string id) => UserLabelPattern().IsMatch(id);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ThreadIdPattern();

    [GeneratedRegex("^Label_[0-9]{1,20}$")]
    private static partial Regex UserLabelPattern();

    /// <summary>The key a change is remembered by between runs (its claim id too).</summary>
    public static string Key(bool add, LabelChange change) => $"{(add ? "label" : "unlabel")}:{change.ThreadId}:{change.LabelId}";

    /// <summary>
    /// What to change: label every owed thread not yet labeled, and unlabel every labeled thread
    /// the cache knows (<paramref name="known"/>) that is no longer owed. A thread whose newest
    /// message is still being judged ("Reading") or that has an unsent draft keeps its label until
    /// it is judged; a thread the cache does not have is left alone, so a cache that was just
    /// rebuilt cannot strip every label. Removals go first: they are few and they are what Mike
    /// expects to see after replying.
    /// </summary>
    /// <remarks>
    /// A record for another label than <paramref name="labelId"/> (the setting was changed, or
    /// cleared to turn this off) has that label taken off, whatever the thread's state. An owed
    /// thread gets the new label at the next sync, once the old one is off and its record gone, so
    /// a removal that fails never leaves a thread with a label no record names. A record that names
    /// no label is taken to be for <paramref name="labelId"/>.
    /// </remarks>
    /// <param name="rows">The Email tab's rows: thread id and state (Owed, Reading, Draft).</param>
    /// <param name="labelId">The label to keep, or "" to keep none.</param>
    /// <param name="held">True for a change (by <see cref="Key"/>) that is waiting after failing.</param>
    public static LabelChanges Plan(
        IEnumerable<(string ThreadId, string State)> rows,
        IReadOnlyDictionary<string, string> labeled,
        Func<IEnumerable<string>, IReadOnlySet<string>> known,
        string labelId,
        Func<string, bool>? held = null,
        int max = MaxCallsPerRun)
    {
        held ??= _ => false;
        var listed = rows.Where(r => IsThreadId(r.ThreadId)).ToList();
        var stays = listed.Select(r => r.ThreadId).ToHashSet(StringComparer.Ordinal);

        var stale = labeled
            .Where(p => p.Value.Length > 0 && p.Value != labelId)
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new LabelChange(p.Key, p.Value));

        var remove = stale.ToList();
        var add = new List<LabelChange>();
        if (labelId.Length > 0)
        {
            var gone = labeled
                .Where(p => (p.Value.Length == 0 || p.Value == labelId) && !stays.Contains(p.Key))
                .Select(p => p.Key)
                .Order(StringComparer.Ordinal)
                .ToList();
            var knownGone = known(gone);
            remove.AddRange(gone.Where(knownGone.Contains).Select(t => new LabelChange(t, labelId)));

            add.AddRange(listed.Where(r => r.State == "Owed" && !labeled.ContainsKey(r.ThreadId))
                .Select(r => r.ThreadId)
                .Distinct()
                .Select(t => new LabelChange(t, labelId)));
        }

        var removing = remove.Where(c => !held(Key(false, c))).Take(max).ToList();
        var adding = add.Where(c => !held(Key(true, c))).Take(max - removing.Count).ToList();
        return new LabelChanges(adding, removing);
    }

    /// <summary>
    /// The run that makes the changes: Haiku, with only <c>label_thread</c> and <c>unlabel_thread</c>
    /// available, and only through the send guard, which lets each claimed call through once with
    /// its claimed input.
    /// </summary>
    public static JobPlan Run(LabelChanges changes, string model)
    {
        var calls = Calls(changes);
        var lines = string.Join('\n', calls.Select(c => $"{c.Tool} {c.Input.ToJsonString(Literal)}"));
        var prompt =
            $"""
            You are running DailyDocket's label job. Mike asked the app to keep a Gmail label on the threads he owes a reply; your only task is to make these label changes exactly.
            First call ToolSearch once with the query "select:{LabelThread},{UnlabelThread}".
            Then make each of these calls exactly once, with exactly these arguments, copied character for character. They are independent, so you may make several at once:
            {lines}
            If a call is refused or fails, do not try it again with different arguments. When every call has been made, reply with the single word DONE.
            """;

        var claims = new JsonArray([.. calls.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id,
            ["tool_name"] = c.Tool,
            ["tool_input"] = c.Input.DeepClone(),
        })]);

        // Every other write is disallowed, and every read, so nothing the run could see can steer it.
        // The two label tools are not allowlisted either: only the guard's allow lets a call run.
        var disallowed = ConnectorTools.Writes.Where(w => w != LabelThread && w != UnlabelThread)
            .Concat(ConnectorTools.Reads)
            .Concat(ConnectorTools.UnusedConnectors)
            .Concat(ConnectorTools.ReaderDisallowedBuiltIns)
            .ToList();
        return new JobPlan(Job, model, prompt, ["ToolSearch"], disallowed, true, calls.Count + 6, new Dictionary<string, string>())
        {
            Claims = claims.ToJsonString(),
            Receipt = false,
        };
    }

    private static List<(string Id, string Tool, JsonObject Input)> Calls(LabelChanges changes)
    {
        static JsonObject Input(LabelChange c) => new() { ["threadId"] = c.ThreadId, ["labelIds"] = new JsonArray(c.LabelId) };
        return
        [
            .. changes.Remove.Select(c => (Key(false, c), UnlabelThread, Input(c))),
            .. changes.Add.Select(c => (Key(true, c), LabelThread, Input(c))),
        ];
    }

    /// <summary>
    /// The planned changes that were made, from the run's captures: a capture of the same call
    /// (thread and label) whose result is not an error. A call the guard refused, or one that never
    /// ran, has no capture, and is tried again at a later sync.
    /// </summary>
    public static LabelChanges Applied(IEnumerable<CapturedCall> captures, LabelChanges planned)
    {
        var made = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in captures)
        {
            bool? add = call.Tool switch { "label_thread" => true, "unlabel_thread" => false, _ => null };
            if (add is null || call.Server != "Gmail" || call.InputString("threadId") is not { } threadId || IsError(call.ResponseText))
            {
                continue;
            }

            foreach (var labelId in LabelsIn(call.Input))
            {
                made.Add(Key(add.Value, new LabelChange(threadId, labelId)));
            }
        }

        return new LabelChanges(
            [.. planned.Add.Where(c => made.Contains(Key(true, c)))],
            [.. planned.Remove.Where(c => made.Contains(Key(false, c)))]);
    }

    /// <summary>
    /// Reads a run's capture files (the capture hook writes one JSON file per call). A file that
    /// cannot be read as a capture is skipped: its call then counts as not made.
    /// </summary>
    public static IEnumerable<CapturedCall> ReadCaptures(string? folder)
    {
        if (folder is null || !Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            CapturedCall? call;
            try
            {
                call = CapturedCall.Parse(File.ReadAllText(file), File.GetLastWriteTimeUtc(file));
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
            {
                // KeyNotFoundException: no tool_name; InvalidOperationException: a field of the wrong kind.
                call = null;
            }

            if (call is not null)
            {
                yield return call;
            }
        }
    }

    private static IEnumerable<string> LabelsIn(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty("labelIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToList()
            : [];

    /// <summary>An error result: text that says so, or a JSON object with an error field.</summary>
    private static bool IsError(string response)
    {
        var text = response.TrimStart();
        if (text.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return JsonNode.Parse(text) is JsonObject o && o.ContainsKey("error");
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
