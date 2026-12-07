using DailyDocket.Core.Claude;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.Jobs;
using DailyDocket.Core.Outbox;
using DailyDocket.Core.Processes;
using DailyDocket.Tests.Fixtures;

namespace DailyDocket.Tests.Jobs;

public sealed class UsageLimitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 18, 0, 0, TimeSpan.Zero); // 10:00 AM Pacific

    [Fact]
    public void The_stream_reports_the_limit_with_its_reset_time()
    {
        // The shape Claude Code 2.1.280 prints on every run (ids made up).
        const string line = """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1796616000,"rateLimitType":"five_hour","overageStatus":"rejected","isUsingOverage":false,"unifiedWindows":{"five_hour":{"utilization":1.0,"resetsAt":1796616000}}},"uuid":"00000000-0000-0000-0000-000000000001","session_id":"00000000-0000-0000-0000-000000000002"}""";

        var notice = StreamJsonParser.Parse(line).ShouldHaveSingleItem().ShouldBeOfType<RateLimitNotice>();

        notice.Rejected.ShouldBeTrue();
        notice.ResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1796616000));
        notice.Window.ShouldBe("five_hour");
    }

    [Fact]
    public void A_run_is_limited_only_when_its_report_or_its_error_says_so()
    {
        var reset = Now.AddHours(3);

        UsageLimit.Recognize(new RateLimitNotice("rejected", reset, "five_hour"), null, Now).ShouldBe(reset);
        UsageLimit.Recognize(new RateLimitNotice("allowed", reset, "five_hour"), "Connection reset", Now).ShouldBeNull();
        UsageLimit.Recognize(null, "The calendar sync failed: max turns", Now).ShouldBeNull();

        // Said in words: the report's reset time if there is one, else a wait of half an hour.
        UsageLimit.Recognize(new RateLimitNotice("allowed", reset, "seven_day"), "You've hit your limit", Now).ShouldBe(reset);
        UsageLimit.Recognize(null, "Claude usage limit reached", Now).ShouldBe(Now + UsageLimit.UnknownResetWait);

        // The older form carried the reset time after a bar.
        UsageLimit.Recognize(null, $"Claude AI usage limit reached|{reset.ToUnixTimeSeconds()}", Now).ShouldBe(reset);

        // A reset time already past is never trusted: it would retry at once, forever.
        UsageLimit.Recognize(new RateLimitNotice("rejected", Now.AddMinutes(-1), "five_hour"), null, Now).ShouldBe(Now + UsageLimit.UnknownResetWait);

        // A report with no usable time does not hide a good one in the error.
        UsageLimit.Recognize(new RateLimitNotice("rejected", null, "five_hour"), $"usage limit reached|{reset.ToUnixTimeSeconds()}", Now).ShouldBe(reset);
        UsageLimit.Recognize(new RateLimitNotice("rejected", Now.AddMinutes(-1), "five_hour"), $"usage limit reached|{reset.ToUnixTimeSeconds()}", Now).ShouldBe(reset);
    }

    [Fact]
    public void The_limit_lasts_until_it_resets_and_a_later_reset_wins()
    {
        var limit = new UsageLimit();
        var changes = 0;
        limit.Changed += () => changes++;

        limit.Reached(Now.AddHours(2), "five_hour");
        limit.Reached(Now.AddHours(1), "five_hour"); // an earlier time does not shorten it
        limit.Reached(Now.AddDays(2), "seven_day");

        changes.ShouldBe(2);
        limit.Until(Now).ShouldBe(Now.AddDays(2));
        limit.IsLimited(Now.AddDays(2)).ShouldBeFalse();
        limit.Describe(Now.AddDays(3), Fixture.Pacific).ShouldBe("");
    }

    [Theory]
    [InlineData(4, "five_hour", "five-hour usage limit is reached", "until 2:00 PM.")]
    [InlineData(20, "seven_day", "weekly usage limit is reached", "until tomorrow at 6:00 AM.")]
    [InlineData(60, null, "Claude's usage limit is reached", "until Wednesday at 10:00 PM.")]
    public void The_banner_says_which_limit_and_when_Claude_is_back(int hours, string? window, string which, string when)
    {
        var text = UsageLimit.Describe(Now.AddHours(hours), window, Now, Fixture.Pacific);

        text.ShouldContain(which);
        text.ShouldContain(when);
        text.ShouldContain("waits in the outbox");
    }

    [Fact]
    public async Task Over_the_limit_no_run_starts()
    {
        var dir = Directory.CreateTempSubdirectory("dd-limit-").FullName;
        try
        {
            var tools = new ToolLocator();

            // No store: a run that started would record itself and fail on it.
            var runner = new JobRunner(tools, new ProcessRunner(tools), new AppPaths(dir), null!, Fixture.Config, Path.Combine(dir, "DailyDocket.Hook.exe"));
            var until = DateTimeOffset.UtcNow.AddHours(2);
            runner.Limit.Reached(until, "five_hour");

            var outcome = await runner.RunAsync(JobPlans.CalendarPull(Fixture.Config(), Now, Fixture.Pacific, "haiku"));

            outcome.Ok.ShouldBeFalse();
            outcome.LimitedUntil.ShouldBe(until);
            outcome.Detail.ShouldNotBeNull().ShouldContain("five-hour usage limit");
            var runs = Path.Combine(dir, "runs");
            (Directory.Exists(runs) && Directory.EnumerateFileSystemEntries(runs).Any()).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Over_the_limit_sends_stay_queued_and_a_refused_send_waits_for_the_reset()
    {
        var dir = Directory.CreateTempSubdirectory("dd-limit-outbox-").FullName;
        try
        {
            var tools = new ToolLocator();
            var runner = new JobRunner(tools, new ProcessRunner(tools), new AppPaths(dir), null!, Fixture.Config, Path.Combine(dir, "DailyDocket.Hook.exe"));
            var store = new MemoryOutbox();
            var worker = new OutboxWorker(store, runner, () => ("haiku", false, "skiddaw"));
            var rsvp = OutboxRules.Action(OutboxKind.CalendarResponse, "event-1", "primary", "accepted", "Group meeting", DateTimeOffset.UtcNow.AddMinutes(-1), "skiddaw");
            store.Save(rsvp);
            var until = DateTimeOffset.UtcNow.AddHours(2);
            runner.Limit.Reached(until, "five_hour");

            // The lane does not even try.
            await worker.SendDueAsync();
            store.Get(rsvp.Id).ShouldNotBeNull().ShouldSatisfyAllConditions(
                i => i.Status.ShouldBe(OutboxStatus.Queued),
                i => i.Attempts.ShouldBe(0));

            // A send the limit refused (it began just before the limit was found): queued for the
            // reset, not held for Mike to check, since nothing went out.
            await worker.SendAsync(rsvp, CancellationToken.None);
            store.Get(rsvp.Id).ShouldNotBeNull().ShouldSatisfyAllConditions(
                i => i.Status.ShouldBe(OutboxStatus.Queued),
                i => i.SendAfter.ShouldBe(until),
                i => i.Problem.ShouldNotBeNull().ShouldContain("usage limit"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class MemoryOutbox : IOutboxStore
    {
        private readonly Dictionary<string, OutboxItem> _items = [];

        public void Save(OutboxItem item) => _items[item.Id] = item;

        public OutboxItem? Get(string id) => _items.GetValueOrDefault(id);

        public IReadOnlyList<OutboxItem> WithStatus(params OutboxStatus[] statuses) => [.. _items.Values.Where(i => statuses.Contains(i.Status))];

        public void Delete(string id) => _items.Remove(id);
    }
}
