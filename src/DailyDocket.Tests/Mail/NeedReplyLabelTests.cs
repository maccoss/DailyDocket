using System.Text.Json;
using System.Text.Json.Nodes;
using DailyDocket.Core.Capture;
using DailyDocket.Core.Jobs;
using DailyDocket.Core.Mail;
using DailyDocket.Hook;

namespace DailyDocket.Tests.Mail;

public sealed class NeedReplyLabelTests : IDisposable
{
    private const string Label = "Label_9";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("dd-labels-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static HashSet<string> Set(params string[] ids) => new(ids, StringComparer.Ordinal);

    /// <summary>Every thread is in the cache.</summary>
    private static IReadOnlySet<string> AllKnown(IEnumerable<string> ids) => ids.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Owed_threads_not_yet_labeled_are_labeled()
    {
        var changes = NeedReplyLabels.Plan([("a1", "Owed"), ("b2", "Owed"), ("c3", "Reading")], Set("b2"), AllKnown);

        changes.Add.ShouldBe(["a1"]);
        changes.Remove.ShouldBeEmpty();
    }

    [Fact]
    public void A_labeled_thread_no_longer_on_the_tab_is_unlabeled()
    {
        // Replied, marked Handled or judged to need no reply: it leaves the tab's rows.
        var changes = NeedReplyLabels.Plan([("a1", "Owed")], Set("a1", "d4"), AllKnown);

        changes.Remove.ShouldBe(["d4"]);
        changes.Add.ShouldBeEmpty();
    }

    [Fact]
    public void A_labeled_thread_being_judged_again_keeps_its_label()
    {
        // Someone wrote again: "Reading" until triage judges the new message. Taking the label off
        // and putting it back a sync later would only flicker.
        var changes = NeedReplyLabels.Plan([("a1", "Reading"), ("b2", "Draft")], Set("a1", "b2"), AllKnown);

        changes.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void A_thread_the_cache_does_not_have_keeps_its_label()
    {
        // A cache just deleted and rebuilt has no rows yet: nothing it lacks is unlabeled.
        var changes = NeedReplyLabels.Plan([], Set("a1", "b2"), ids => Set("b2"));

        changes.Remove.ShouldBe(["b2"]);
    }

    [Fact]
    public void One_run_makes_at_most_the_cap_with_removals_first()
    {
        var owed = Enumerable.Range(0, 30).Select(i => ($"t{i:00}", "Owed"));
        var changes = NeedReplyLabels.Plan(owed, Set("gone1", "gone2"), AllKnown, max: 10);

        changes.Remove.ShouldBe(["gone1", "gone2"]);
        changes.Add.Count.ShouldBe(8);
    }

    [Fact]
    public void An_id_that_is_not_a_thread_id_is_never_used()
    {
        var changes = NeedReplyLabels.Plan([("../x", "Owed"), ("a1", "Owed")], Set(), AllKnown);

        changes.Add.ShouldBe(["a1"]);
        NeedReplyLabels.Mark(_dir, "../escape", Now, "pc");
        Directory.Exists(NeedReplyLabels.FolderIn(_dir)).ShouldBeFalse();
    }

    [Fact]
    public void Marks_round_trip_through_the_data_repository()
    {
        NeedReplyLabels.Mark(_dir, "19abc", Now, "gable");
        NeedReplyLabels.Mark(_dir, "19def", Now, "gable");
        NeedReplyLabels.Unmark(_dir, "19abc");

        NeedReplyLabels.Load(_dir).ShouldBe(["19def"]);
        File.ReadAllText(Path.Combine(NeedReplyLabels.FolderIn(_dir), "19def.yaml")).ShouldBe("labeled: 2026-12-14T18:00:00Z\nby: \"gable\"\n");
    }

    [Fact]
    public void The_run_can_only_add_or_remove_the_one_label()
    {
        var plan = NeedReplyLabels.Run(new LabelChanges(["a1"], ["b2"]), Label, "haiku");

        plan.AllowedTools.ShouldBe(["ToolSearch"]);
        plan.DisallowedTools.ShouldNotContain(NeedReplyLabels.LabelThread);
        plan.DisallowedTools.ShouldNotContain(NeedReplyLabels.UnlabelThread);
        plan.DisallowedTools.ShouldContain(ConnectorTools.Gmail + "reply");
        plan.DisallowedTools.ShouldContain(ConnectorTools.GetThread);
        plan.DisallowedTools.ShouldContain(ConnectorTools.Gmail + "update_message_labels");
        plan.Claims.ShouldNotBeNull();
        plan.Prompt.ShouldContain("unlabel_thread {\"threadId\":\"b2\",\"labelIds\":[\"Label_9\"]}");
        plan.Prompt.ShouldContain("label_thread {\"threadId\":\"a1\",\"labelIds\":[\"Label_9\"]}");
    }

    [Fact]
    public void The_guard_lets_each_claimed_change_through_once_and_nothing_else()
    {
        var plan = NeedReplyLabels.Run(new LabelChanges(["a1", "a2"], ["b2"]), Label, "haiku");
        var claims = Path.Combine(_dir, "claims.json");
        File.WriteAllText(claims, plan.Claims);

        string Decide(string tool, string thread, string label) =>
            SendGuard.Decide(new JsonObject
            {
                ["tool_name"] = tool,
                ["tool_input"] = new JsonObject { ["threadId"] = thread, ["labelIds"] = new JsonArray(label) },
            }.ToJsonString(), claims);

        Decide(NeedReplyLabels.LabelThread, "a1", Label).ShouldContain("\"allow\"");
        Decide(NeedReplyLabels.LabelThread, "a2", Label).ShouldContain("\"allow\"");
        Decide(NeedReplyLabels.UnlabelThread, "b2", Label).ShouldContain("\"allow\"");

        // A second time, a thread nobody claimed, or taking a thread out of the inbox: refused.
        Decide(NeedReplyLabels.LabelThread, "a1", Label).ShouldContain("\"deny\"");
        Decide(NeedReplyLabels.LabelThread, "zz", Label).ShouldContain("\"deny\"");
        Decide(NeedReplyLabels.UnlabelThread, "a1", "INBOX").ShouldContain("\"deny\"");
    }

    private static CapturedCall Captured(string tool, string thread, string label, string response = """{"id":"x"}""") =>
        new(ConnectorTools.Gmail + tool, JsonSerializer.SerializeToElement(new { threadId = thread, labelIds = new[] { label } }), response, "toolu_1", "s", Now);

    [Fact]
    public void Only_captured_calls_for_the_label_count_as_made()
    {
        var applied = NeedReplyLabels.Applied(
            [
                Captured("label_thread", "a1", Label),
                Captured("label_thread", "a1", Label),
                Captured("label_thread", "a2", "OTHER"),
                Captured("label_thread", "a3", Label, "Error: thread not found"),
                Captured("unlabel_thread", "b2", Label),
                Captured("get_thread", "c3", Label),
            ],
            Label);

        applied.Add.ShouldBe(["a1"]);
        applied.Remove.ShouldBe(["b2"]);
    }

    [Fact]
    public void Captures_are_read_from_the_run_folder()
    {
        var capture = new JsonObject
        {
            ["tool_name"] = NeedReplyLabels.LabelThread,
            ["tool_input"] = new JsonObject { ["threadId"] = "a1", ["labelIds"] = new JsonArray(Label) },
            ["tool_response"] = """{"id":"a1"}""",
            ["tool_use_id"] = "toolu_9",
        };
        File.WriteAllText(Path.Combine(_dir, "20261214T180000000-toolu_9.json"), capture.ToJsonString());
        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{");

        NeedReplyLabels.Applied(NeedReplyLabels.ReadCaptures(_dir), Label).Add.ShouldBe(["a1"]);
        NeedReplyLabels.ReadCaptures(Path.Combine(_dir, "missing")).ShouldBeEmpty();
    }
}
