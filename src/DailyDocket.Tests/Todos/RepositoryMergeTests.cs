using DailyDocket.Core.Todos;

namespace DailyDocket.Tests.Todos;

public sealed class RepositoryMergeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(-8));

    private static TodoItem Common() =>
        new("t1", "Review the assay draft", "Check figure 3.", new DateOnly(2026, 12, 9), ["project-a"], 1, false, null, Now.AddDays(-1), null, Now, "skiddaw");

    private static string Text(TodoItem t) => DataRepository.Format(t);

    private static TodoItem Merged(TodoItem common, TodoItem remote, TodoItem local) =>
        DataRepository.Parse("t1", RepositoryMerge.Merge("todos/t1.md", Text(common), Text(remote), Text(local))!.Text!)!;

    [Fact]
    public void Different_fields_changed_on_each_computer_both_survive()
    {
        var c = Common();
        var remote = c with { Rank = 0.5, Updated = Now.AddMinutes(1), UpdatedOn = "skiddaw" };
        var local = c with { Done = true, DoneAt = Now.AddMinutes(2), Due = null, Updated = Now.AddMinutes(2), UpdatedOn = "pillar" };

        var m = Merged(c, remote, local);

        m.Rank.ShouldBe(0.5);
        m.Done.ShouldBeTrue();
        m.DoneAt.ShouldBe(Now.AddMinutes(2));
        m.Due.ShouldBeNull();
        m.Updated.ShouldBe(Now.AddMinutes(2));
        m.UpdatedOn.ShouldBe("pillar");
    }

    [Fact]
    public void The_same_field_changed_on_both_takes_the_later_edit()
    {
        var c = Common();
        var remote = c with { Title = "Remote title", Tags = ["project-a", "paper"], Updated = Now.AddMinutes(5), UpdatedOn = "skiddaw" };
        var local = c with { Title = "Local title", Tags = ["project-a"], Rank = 3, Updated = Now.AddMinutes(1), UpdatedOn = "pillar" };

        var m = Merged(c, remote, local);

        m.Title.ShouldBe("Remote title");
        m.Tags.ShouldBe(["project-a", "paper"]);
        m.Rank.ShouldBe(3);
    }

    [Fact]
    public void Notes_changed_differently_on_both_keep_both_texts()
    {
        var c = Common();
        var remote = c with { Notes = "Ask Sam about the controls.", Updated = Now.AddMinutes(1), UpdatedOn = "skiddaw" };
        var local = c with { Notes = "Send to Pat by Friday.", Updated = Now.AddMinutes(2), UpdatedOn = "pillar" };

        var notes = Merged(c, remote, local).Notes;

        notes.ShouldStartWith("Send to Pat by Friday.");
        notes.ShouldContain("(Also written on skiddaw:)");
        notes.ShouldEndWith("Ask Sam about the controls.");
    }

    [Fact]
    public void Notes_with_a_line_added_on_one_side_take_the_longer_text()
    {
        var c = Common();
        var remote = c with { Notes = "Check figure 3.\nAnd the supplement.", Updated = Now.AddMinutes(1) };
        var local = c with { Notes = "Check figure 3.\nAnd the supplement.\nThen the methods.", Updated = Now.AddMinutes(2) };

        Merged(c, remote, local).Notes.ShouldBe("Check figure 3.\nAnd the supplement.\nThen the methods.");
    }

    [Fact]
    public void Notes_that_only_share_words_keep_both_instructions()
    {
        // "send the draft." is inside "Do not send the draft.", but they say opposite things.
        var c = Common() with { Notes = "Review the draft." };
        var remote = c with { Notes = "Do not send the draft.", Updated = Now.AddMinutes(1), UpdatedOn = "skiddaw" };
        var local = c with { Notes = "send the draft.", Updated = Now.AddMinutes(2), UpdatedOn = "pillar" };

        Merged(c, remote, local).Notes.ShouldBe("send the draft.\n\n(Also written on skiddaw:)\nDo not send the draft.");
    }

    [Theory]
    [InlineData("a\nb\nc", "b\nc", true)]
    [InlineData("a\nb\nc", "a\nc", false)]
    [InlineData("Do not send the draft.", "send the draft.", false)]
    public void Notes_hold_another_only_by_whole_lines_together(string whole, string part, bool holds) =>
        RepositoryMerge.HoldsLines(whole, part).ShouldBe(holds);

    [Fact]
    public void Deleted_on_one_side_and_edited_on_the_other_keeps_the_edit()
    {
        var c = Text(Common());
        var edited = Text(Common() with { Title = "Edited" });

        RepositoryMerge.Merge("todos/t1.md", c, null, edited)!.Text.ShouldBe(edited);
        RepositoryMerge.Merge("todos/t1.md", c, edited, null)!.Text.ShouldBe(edited);
    }

    [Fact]
    public void An_unreadable_task_is_not_merged()
    {
        RepositoryMerge.Merge("todos/t1.md", Text(Common()), "not front matter", Text(Common())).ShouldBeNull();
    }

    [Fact]
    public void An_unreadable_task_is_not_kept_over_a_deletion()
    {
        // Kept, it would be skipped on loading: the task would vanish with no banner.
        RepositoryMerge.Merge("todos/t1.md", Text(Common()), null, "not front matter").ShouldBeNull();
    }

    [Fact]
    public void An_unreadable_common_version_is_not_merged()
    {
        var c = Common();
        RepositoryMerge.Merge("todos/t1.md", "not front matter", Text(c with { Rank = 0.5 }), Text(c with { Done = true })).ShouldBeNull();
    }

    [Fact]
    public void Only_a_readable_handled_mark_is_chosen()
    {
        const string valid = "upTo: \"1764950000.000100\"\nat: 2026-12-05T09:00:00-08:00\nmachine: skiddaw\n";
        const string noUpTo = "at: 2026-12-05T10:00:00-08:00\nmachine: pillar\n";

        RepositoryMerge.Merge("handled/slack/C1~main.yaml", null, valid, noUpTo)!.Text.ShouldBe(valid);
        RepositoryMerge.Merge("handled/slack/C1~main.yaml", null, noUpTo, noUpTo).ShouldBeNull();
        RepositoryMerge.Merge("handled/slack/C1~main.yaml", valid, null, noUpTo).ShouldBeNull();
    }

    [Fact]
    public void A_conversation_marked_handled_on_both_keeps_the_later_mark()
    {
        const string earlier = "upTo: \"1764950000.000100\"\nat: 2026-12-05T09:00:00-08:00\nmachine: skiddaw\n";
        const string later = "upTo: \"1764950900.000200\"\nat: 2026-12-05T09:15:00-08:00\nmachine: pillar\n";

        RepositoryMerge.Merge("handled/slack/C1~main.yaml", null, earlier, later)!.Text.ShouldBe(later);
        RepositoryMerge.Merge("handled/slack/C1~main.yaml", null, later, earlier)!.Text.ShouldBe(later);
    }

    [Theory]
    [InlineData("todos/t1.md", true)]
    [InlineData("handled/email/abc.yaml", true)]
    [InlineData("config/docket.yaml", false)]
    [InlineData("todos/readme.txt", false)]
    public void Only_tasks_and_handled_marks_are_merged(string path, bool merged) =>
        RepositoryMerge.CanMerge(path).ShouldBe(merged);
}
