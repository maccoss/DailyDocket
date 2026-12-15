using System.Text.Json;
using System.Text.Json.Nodes;
using DailyDocket.Core.Capture;
using DailyDocket.Core.Jobs;
using DailyDocket.Core.Mail;
using DailyDocket.Hook;
using Microsoft.Extensions.Logging.Abstractions;

namespace DailyDocket.Tests.Mail;

public sealed class NeedReplyLabelTests : IDisposable
{
    private const string Label = "Label_9";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("dd-labels-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Threads recorded as carrying <see cref="Label"/>.</summary>
    private static Dictionary<string, string> Labeled(params string[] ids) => ids.ToDictionary(id => id, _ => Label, StringComparer.Ordinal);

    private static HashSet<string> Set(params string[] ids) => new(ids, StringComparer.Ordinal);

    /// <summary>Every thread is in the cache.</summary>
    private static IReadOnlySet<string> AllKnown(IEnumerable<string> ids) => ids.ToHashSet(StringComparer.Ordinal);

    private static LabelChange C(string thread, string label = Label) => new(thread, label);

    [Fact]
    public void Owed_threads_not_yet_labeled_are_labeled()
    {
        var changes = NeedReplyLabels.Plan([("a1", "Owed"), ("b2", "Owed"), ("c3", "Reading")], Labeled("b2"), AllKnown, Label);

        changes.Add.ShouldBe([C("a1")]);
        changes.Remove.ShouldBeEmpty();
    }

    [Fact]
    public void A_labeled_thread_no_longer_on_the_tab_is_unlabeled()
    {
        // Replied, marked Handled or judged to need no reply: it leaves the tab's rows.
        var changes = NeedReplyLabels.Plan([("a1", "Owed")], Labeled("a1", "d4"), AllKnown, Label);

        changes.Remove.ShouldBe([C("d4")]);
        changes.Add.ShouldBeEmpty();
    }

    [Fact]
    public void A_labeled_thread_being_judged_again_keeps_its_label()
    {
        // Someone wrote again: "Reading" until triage judges the new message. Taking the label off
        // and putting it back a sync later would only flicker.
        var changes = NeedReplyLabels.Plan([("a1", "Reading"), ("b2", "Draft")], Labeled("a1", "b2"), AllKnown, Label);

        changes.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void A_thread_the_cache_does_not_have_keeps_its_label()
    {
        // A cache just deleted and rebuilt has no rows yet: nothing it lacks is unlabeled.
        var changes = NeedReplyLabels.Plan([], Labeled("a1", "b2"), ids => Set("b2"), Label);

        changes.Remove.ShouldBe([C("b2")]);
    }

    [Fact]
    public void One_run_makes_at_most_the_cap_with_removals_first()
    {
        var owed = Enumerable.Range(0, 30).Select(i => ($"t{i:00}", "Owed"));
        var changes = NeedReplyLabels.Plan(owed, Labeled("gone1", "gone2"), AllKnown, Label, max: 10);

        changes.Remove.ShouldBe([C("gone1"), C("gone2")]);
        changes.Add.Count.ShouldBe(8);
    }

    [Fact]
    public void A_changed_label_comes_off_first_and_the_new_one_goes_on_a_sync_later()
    {
        // The old label comes off whatever the thread's state, even when the cache lacks it; the
        // owed thread is not relabeled in the same run, so a failed removal leaves its record.
        var labeled = new Dictionary<string, string> { ["a1"] = "Label_3", ["b2"] = "Label_3" };
        var changes = NeedReplyLabels.Plan([("a1", "Owed"), ("c3", "Owed")], labeled, ids => Set(), Label);

        changes.Remove.ShouldBe([C("a1", "Label_3"), C("b2", "Label_3")]);
        changes.Add.ShouldBe([C("c3")]);
    }

    [Fact]
    public void Clearing_the_setting_takes_every_label_off()
    {
        var changes = NeedReplyLabels.Plan([("a1", "Owed"), ("c3", "Owed")], Labeled("a1", "b2"), ids => Set(), "");

        changes.Remove.ShouldBe([C("a1"), C("b2")]);
        changes.Add.ShouldBeEmpty();
    }

    [Fact]
    public void A_record_that_names_no_label_counts_as_the_current_label()
    {
        var labeled = new Dictionary<string, string> { ["a1"] = "", ["b2"] = "" };
        var changes = NeedReplyLabels.Plan([("a1", "Owed")], labeled, AllKnown, Label);

        changes.Remove.ShouldBe([C("b2")]);
        changes.Add.ShouldBeEmpty();
        NeedReplyLabels.Plan([], labeled, AllKnown, "").IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void A_held_change_is_left_out()
    {
        var changes = NeedReplyLabels.Plan([("a1", "Owed"), ("a2", "Owed")], Labeled("d4"), AllKnown, Label,
            key => key == NeedReplyLabels.Key(true, C("a1")) || key == NeedReplyLabels.Key(false, C("d4")));

        changes.Add.ShouldBe([C("a2")]);
        changes.Remove.ShouldBeEmpty();
    }

    [Fact]
    public void An_id_that_is_not_a_thread_id_is_never_used()
    {
        var changes = NeedReplyLabels.Plan([("../x", "Owed"), ("a1", "Owed")], Labeled(), AllKnown, Label);

        changes.Add.ShouldBe([C("a1")]);
        NeedReplyLabels.Mark(_dir, "../escape", Label);
        Directory.Exists(NeedReplyLabels.FolderIn(_dir)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Label_40", true)]
    [InlineData("INBOX", false)]
    [InlineData("TRASH", false)]
    [InlineData("UNREAD", false)]
    [InlineData("Need Action/Reply", false)]
    [InlineData("Label_", false)]
    public void Only_a_users_own_label_is_used(string id, bool ok) => NeedReplyLabels.IsUserLabel(id).ShouldBe(ok);

    [Fact]
    public void Marks_round_trip_through_the_data_repository()
    {
        NeedReplyLabels.Mark(_dir, "19abc", Label);
        NeedReplyLabels.Mark(_dir, "19def", Label);
        NeedReplyLabels.Mark(_dir, "19fed", "INBOX");
        NeedReplyLabels.Unmark(_dir, "19abc");
        File.WriteAllText(Path.Combine(NeedReplyLabels.FolderIn(_dir), "19old.yaml"), "labeled: 2026-12-14T18:00:00Z\nby: \"gable\"\n");

        NeedReplyLabels.Load(_dir).ShouldBe(new Dictionary<string, string> { ["19def"] = Label, ["19old"] = "" }, ignoreOrder: true);

        // The same on every computer, so two that label one thread before syncing agree.
        File.ReadAllText(Path.Combine(NeedReplyLabels.FolderIn(_dir), "19def.yaml")).ShouldBe("label: Label_9\n");
    }

    [Fact]
    public void The_run_can_only_add_or_remove_the_planned_labels()
    {
        var plan = NeedReplyLabels.Run(new LabelChanges([C("a1")], [C("b2", "Label_3")]), "haiku");

        plan.AllowedTools.ShouldBe(["ToolSearch"]);
        plan.DisallowedTools.ShouldNotContain(NeedReplyLabels.LabelThread);
        plan.DisallowedTools.ShouldNotContain(NeedReplyLabels.UnlabelThread);
        plan.DisallowedTools.ShouldContain(ConnectorTools.Gmail + "reply");
        plan.DisallowedTools.ShouldContain(ConnectorTools.GetThread);
        plan.DisallowedTools.ShouldContain(ConnectorTools.Gmail + "update_message_labels");
        plan.Claims.ShouldNotBeNull();
        plan.Prompt.ShouldContain("unlabel_thread {\"threadId\":\"b2\",\"labelIds\":[\"Label_3\"]}");
        plan.Prompt.ShouldContain("label_thread {\"threadId\":\"a1\",\"labelIds\":[\"Label_9\"]}");
    }

    private static string Decide(string claims, string tool, string thread, string label) =>
        SendGuard.Decide(new JsonObject
        {
            ["tool_name"] = tool,
            ["tool_input"] = new JsonObject { ["threadId"] = thread, ["labelIds"] = new JsonArray(label) },
        }.ToJsonString(), claims);

    private string Claims(LabelChanges changes, string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, NeedReplyLabels.Run(changes, "haiku").Claims);
        return path;
    }

    [Fact]
    public void The_guard_lets_each_claimed_change_through_once_and_nothing_else()
    {
        var claims = Claims(new LabelChanges([C("a1"), C("a2")], [C("b2"), C("b3")]), "claims.json");

        // With several claims for a tool, Claude's call must match one exactly: taking a thread out
        // of the inbox is refused while every claim is still unused.
        Decide(claims, NeedReplyLabels.UnlabelThread, "b2", "INBOX").ShouldContain("\"deny\"");
        Decide(claims, NeedReplyLabels.LabelThread, "zz", Label).ShouldContain("\"deny\"");

        Decide(claims, NeedReplyLabels.LabelThread, "a1", Label).ShouldContain("\"allow\"");
        Decide(claims, NeedReplyLabels.LabelThread, "a2", Label).ShouldContain("\"allow\"");
        Decide(claims, NeedReplyLabels.UnlabelThread, "b2", Label).ShouldContain("\"allow\"");

        // A second time: refused.
        Decide(claims, NeedReplyLabels.LabelThread, "a1", Label).ShouldContain("\"deny\"");
    }

    [Fact]
    public void With_one_claim_for_a_tool_the_guard_sends_the_claimed_call_whatever_Claude_typed()
    {
        // The guard's one-claim rule: the claim's input replaces Claude's, so INBOX never reaches Gmail.
        var claims = Claims(new LabelChanges([], [C("b2")]), "one.json");

        var decision = JsonNode.Parse(Decide(claims, NeedReplyLabels.UnlabelThread, "b2", "INBOX"))!["hookSpecificOutput"]!;

        decision["permissionDecision"]!.GetValue<string>().ShouldBe("allow");
        decision["updatedInput"]!.ToJsonString().ShouldBe("{\"threadId\":\"b2\",\"labelIds\":[\"Label_9\"]}");
    }

    private static CapturedCall Captured(string tool, string thread, string label, string response = """{"id":"x"}""") =>
        new(ConnectorTools.Gmail + tool, JsonSerializer.SerializeToElement(new { threadId = thread, labelIds = new[] { label } }), response, "toolu_1", "s", Now);

    [Fact]
    public void Only_captured_calls_for_planned_changes_count_as_made()
    {
        var planned = new LabelChanges([C("a1"), C("a2"), C("a3")], [C("b2"), C("b3", "Label_3")]);
        var applied = NeedReplyLabels.Applied(
            [
                Captured("label_thread", "a1", Label),
                Captured("label_thread", "a1", Label),
                Captured("label_thread", "a2", "OTHER"),
                Captured("label_thread", "a3", Label, "Error: thread not found"),
                Captured("unlabel_thread", "b2", Label),
                Captured("unlabel_thread", "b3", "Label_3"),
                Captured("label_thread", "zz", Label),
                Captured("get_thread", "c3", Label),
            ],
            planned);

        applied.Add.ShouldBe([C("a1")]);
        applied.Remove.ShouldBe([C("b2"), C("b3", "Label_3")]);
    }

    [Fact]
    public void Captures_are_read_from_the_run_folder()
    {
        WriteCapture(_dir, NeedReplyLabels.LabelThread, "a1", Label, "toolu_9");
        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{");
        File.WriteAllText(Path.Combine(_dir, "nameless.json"), "{\"tool_input\":{}}");
        File.WriteAllText(Path.Combine(_dir, "wrong.json"), "{\"tool_name\":5}");

        NeedReplyLabels.Applied(NeedReplyLabels.ReadCaptures(_dir), new LabelChanges([C("a1")], [])).Add.ShouldBe([C("a1")]);
        NeedReplyLabels.ReadCaptures(Path.Combine(_dir, "missing")).ShouldBeEmpty();
    }

    private static void WriteCapture(string folder, string tool, string thread, string label, string id)
    {
        var capture = new JsonObject
        {
            ["tool_name"] = tool,
            ["tool_input"] = new JsonObject { ["threadId"] = thread, ["labelIds"] = new JsonArray(label) },
            ["tool_response"] = $$"""{"id":"{{thread}}"}""",
            ["tool_use_id"] = id,
        };
        File.WriteAllText(Path.Combine(folder, $"20261214T180000000-{id}.json"), capture.ToJsonString());
    }

    /// <summary>A labeler over a temporary repository, with a run that makes every claimed call but those for <see cref="Failing"/> threads.</summary>
    private sealed class Rig(string dir)
    {
        private int _runs;
        private NeedReplyLabeler? _labeler;

        public string LabelId { get; set; } = Label;
        public List<(string ThreadId, string State)> Rows { get; } = [];
        public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);
        public List<JobPlan> Plans { get; } = [];
        public List<string> Notes { get; } = [];
        public DateTimeOffset Clock { get; set; } = Now;
        public Func<IEnumerable<(string ThreadId, string State)>>? RowsOverride { get; set; }

        public string Root => Path.Combine(dir, "repo");

        private NeedReplyLabeler Labeler => _labeler ??= new NeedReplyLabeler(
            () => Root, () => LabelId, () => RowsOverride?.Invoke() ?? Rows, AllKnown, () => "haiku", Notes.Add, () => Clock, NullLogger.Instance);

        public Task<IReadOnlyList<JobOutcome>> SyncAsync(bool mailOk = true) =>
            Labeler.KeepAsync([new JobOutcome(JobPlans.Mail, mailOk, null, 0, null)], RunAsync);

        private Task<JobOutcome> RunAsync(JobPlan plan)
        {
            Plans.Add(plan);
            var folder = Path.Combine(dir, $"run{++_runs}");
            Directory.CreateDirectory(folder);
            var made = 0;
            foreach (var claim in JsonNode.Parse(plan.Claims!)!.AsArray())
            {
                var input = claim!["tool_input"]!;
                var thread = input["threadId"]!.GetValue<string>();
                if (!Failing.Contains(thread))
                {
                    WriteCapture(folder, claim["tool_name"]!.GetValue<string>(), thread, input["labelIds"]![0]!.GetValue<string>(), $"toolu_{++made}");
                }
            }

            return Task.FromResult(new JobOutcome(plan.Job, true, null, made, null) { CaptureFolder = folder });
        }
    }

    [Fact]
    public async Task The_labeler_records_what_it_changed()
    {
        var rig = new Rig(_dir);
        rig.Rows.AddRange([("a1", "Owed"), ("a2", "Owed")]);

        (await rig.SyncAsync()).ShouldHaveSingleItem().Job.ShouldBe(NeedReplyLabels.Job);
        NeedReplyLabels.Load(rig.Root).Keys.ShouldBe(["a1", "a2"], ignoreOrder: true);
        rig.Notes.ShouldBe(["Need-reply label: 2 added, 0 removed"]);

        rig.Rows.RemoveAt(0);
        await rig.SyncAsync();
        NeedReplyLabels.Load(rig.Root).Keys.ShouldBe(["a2"]);

        // Nothing to change: no run.
        (await rig.SyncAsync()).ShouldBeEmpty();
        rig.Plans.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_labeler_runs_only_after_a_pull_that_worked()
    {
        var rig = new Rig(_dir);
        rig.Rows.Add(("a1", "Owed"));

        (await rig.SyncAsync(mailOk: false)).ShouldBeEmpty();
        rig.Plans.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("INBOX")]
    [InlineData("Need Action/Reply")]
    public async Task The_labeler_refuses_a_label_that_is_not_the_users_own(string labelId)
    {
        var rig = new Rig(_dir) { LabelId = labelId };
        rig.Rows.Add(("a1", "Owed"));

        (await rig.SyncAsync()).ShouldBeEmpty();
        rig.Plans.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_change_that_keeps_failing_waits_longer_each_time()
    {
        var rig = new Rig(_dir);
        rig.Rows.Add(("a1", "Owed"));
        rig.Failing.Add("a1");

        await rig.SyncAsync(); // first failure: tried again at the next sync
        await rig.SyncAsync(); // second: waits an hour
        rig.Plans.Count.ShouldBe(2);

        rig.Clock = Now.AddMinutes(30);
        (await rig.SyncAsync()).ShouldBeEmpty();
        rig.Plans.Count.ShouldBe(2);

        rig.Clock = Now.AddMinutes(61);
        await rig.SyncAsync(); // third: waits two hours
        rig.Plans.Count.ShouldBe(3);
        rig.Clock = Now.AddMinutes(61 + 119);
        await rig.SyncAsync();
        rig.Plans.Count.ShouldBe(3);

        // Once it works, it is forgotten.
        rig.Failing.Clear();
        rig.Clock = Now.AddHours(4);
        await rig.SyncAsync();
        NeedReplyLabels.Load(rig.Root).Keys.ShouldBe(["a1"]);
        NeedReplyLabeler.WaitAfter(20).ShouldBe(NeedReplyLabeler.LongestWait);
    }

    [Fact]
    public async Task A_failing_change_does_not_hold_back_the_others()
    {
        var rig = new Rig(_dir);
        rig.Rows.Add(("a1", "Owed"));
        rig.Failing.Add("a1");
        await rig.SyncAsync();
        await rig.SyncAsync();

        rig.Rows.Add(("a2", "Owed"));
        await rig.SyncAsync();

        rig.Plans[^1].Prompt.ShouldContain("\"a2\"");
        rig.Plans[^1].Prompt.ShouldNotContain("\"a1\"");
        NeedReplyLabels.Load(rig.Root).Keys.ShouldBe(["a2"]);
    }

    [Fact]
    public async Task A_problem_in_the_label_step_never_stops_the_sync()
    {
        // Anything thrown (a capture, the cache, the repository) is logged, not passed on to the
        // sync timer, which would stop syncing until a restart.
        var rig = new Rig(_dir) { RowsOverride = () => throw new KeyNotFoundException("tool_name") };

        (await rig.SyncAsync()).ShouldBeEmpty();
    }
}
