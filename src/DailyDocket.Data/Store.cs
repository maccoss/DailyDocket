using System.Text.Json;
using Dapper;
using DailyDocket.Core.Calendar;
using DailyDocket.Core.Configuration;
using DailyDocket.Core.Jobs;
using DailyDocket.Core.Mail;
using DailyDocket.Core.Slack;
using DailyDocket.Core.Todos;
using Microsoft.Data.Sqlite;

namespace DailyDocket.Data;

/// <summary>A thread on the Email tab.</summary>
/// <param name="State">Owed (Claude says he owes a reply), Draft (an unsent draft), or Reading (not judged yet).</param>
public sealed record MailRow(
    string ThreadId, string State, string WaitingOn, string Subject, string Snippet, DateTimeOffset? WaitingSince, string? Why, bool Unread, bool RepliedEarlier);

/// <summary>A conversation on the Slack tab.</summary>
public sealed record SlackRow(string Key, string State, string From, string Where, bool IsDm, string Text, DateTimeOffset When, string? Why, string? Permalink, string LastTs = "");

/// <summary>The nightly deep sweep's reach: threads it saw since <paramref name="SeenSince"/> whose wait began before <paramref name="OlderThan"/>.</summary>
public readonly record struct DeepWindow(DateTimeOffset SeenSince, DateTimeOffset OlderThan);

/// <summary>How many items the tabs hide, and why, so the rules stay checkable.</summary>
public sealed record MailCounts(int Owed, int Reading, int Quiet, int Handled = 0);

/// <summary>Reads and writes the cache for the jobs and the tabs.</summary>
public sealed class Store
{
    private readonly DocketDatabase _db;

    public Store(DocketDatabase db) => _db = db;

    public DocketDatabase Database => _db;

    // ---- calendar ----------------------------------------------------------------

    public IReadOnlyList<CalendarEvent> Events(DateTimeOffset from, DateTimeOffset to)
    {
        using var c = _db.Connect();
        return
        [
            .. c.Query("SELECT * FROM calendar_event WHERE end_utc > @from AND start_utc < @to ORDER BY start_utc",
                    new { from = DocketDatabase.Iso(from), to = DocketDatabase.Iso(to) })
                .Select(r => new CalendarEvent(
                    (string)r.event_id,
                    (string)r.calendar_key,
                    DocketDatabase.FromIso((string)r.start_utc)!.Value,
                    DocketDatabase.FromIso((string)r.end_utc)!.Value,
                    (long)r.all_day != 0,
                    (string)r.title,
                    (string)r.location,
                    (int)(long)r.guests,
                    (string?)r.my_response,
                    (string?)r.html_link,
                    (string)r.status,
                    (string?)r.event_type,
                    DocketDatabase.FromIso((string?)r.updated_utc),
                    (string?)r.content_hash,
                    (string?)r.join_link)),
        ];
    }

    public IReadOnlyList<ScheduleDay> Schedule(DocketConfig config, DateTimeOffset now, TimeZoneInfo zone)
    {
        var days = config.Schedule.Days;
        return CalendarRules.Build(Events(now.AddDays(-1), now.AddDays(days + 2)), config, now, days, zone);
    }

    // ---- mail ---------------------------------------------------------------------

    /// <summary>How long a thread on the Email tab goes without a fresh read.</summary>
    public static readonly TimeSpan OwedRecheck = TimeSpan.FromMinutes(10);

    /// <summary>How long any other recently active thread goes without a fresh read.</summary>
    public static readonly TimeSpan RecentRecheck = TimeSpan.FromMinutes(30);

    /// <summary>How recent a thread's newest message must be for it to be read again on a timer.</summary>
    public static readonly TimeSpan RecentActivity = TimeSpan.FromDays(2);

    /// <summary>
    /// Threads a pull must read: new ones, ones whose search named a message no read has seen, and
    /// ones due for a fresh read. The first two come first.
    /// </summary>
    /// <remarks>
    /// A search cannot be trusted to show that a thread moved on. It names one matching message,
    /// not the thread's newest, and it never names a reply he sent from Gmail, since the sweep
    /// searches the inbox: a thread he answered there stayed on the tab, and so did one where the
    /// answer to his reply ("Thanks") went unmatched for hours (November 2026). So a thread he may
    /// owe, or one with a message in the last two days, is read again every few pulls. The search's
    /// message counts only when no read has stored it; comparing it with the newest message read,
    /// as before, read every thread he had answered three times a pull, forever. A thread whose
    /// reads keep failing goes behind the rest of its group: 39 threads too big to read once took
    /// every read of every pull while about 600 waited.
    /// </remarks>
    public IReadOnlyList<string> ThreadsToRead(DateTimeOffset seenSince, DateTimeOffset now, int max)
    {
        using var c = _db.Connect();
        return
        [
            .. c.Query<string>(
                """
                SELECT t.thread_id FROM email_thread t
                LEFT JOIN verdict v ON v.source = 'mail' AND v.item_key = t.thread_id
                WHERE t.seen_utc >= @since AND (
                    t.read_message_id IS NULL
                    OR NOT EXISTS (SELECT 1 FROM email_message m WHERE m.message_id = t.newest_message_id)
                    OR ((t.category = 'Draft' OR (t.category = 'Open' AND (v.needs_reply IS NULL OR v.needs_reply = 1)))
                        AND (t.read_utc IS NULL OR t.read_utc < @owedBefore))
                    OR (t.category IN ('Open', 'LastWord', 'Informed')
                        AND EXISTS (SELECT 1 FROM email_message m WHERE m.thread_id = t.thread_id AND m.date_utc >= @recent)
                        AND (t.read_utc IS NULL OR t.read_utc < @recentBefore)))
                ORDER BY CASE WHEN t.read_message_id IS NULL
                    OR NOT EXISTS (SELECT 1 FROM email_message m WHERE m.message_id = t.newest_message_id) THEN 0 ELSE 1 END,
                    COALESCE(t.read_failures, 0),
                    t.seen_utc DESC
                LIMIT @max
                """,
                new
                {
                    since = DocketDatabase.Iso(seenSince),
                    owedBefore = DocketDatabase.Iso(now - OwedRecheck),
                    recentBefore = DocketDatabase.Iso(now - RecentRecheck),
                    recent = DocketDatabase.Iso(now - RecentActivity),
                    max,
                }),
        ];
    }

    /// <summary>The Email tab: unsent drafts first, then what he owes, oldest wait first.</summary>
    /// <param name="deep">
    /// The nightly deep sweep's window: threads it saw (since its start) whose wait began before the
    /// live window (older than) are shown too, so old unanswered threads surface. Null: none.
    /// </param>
    public (IReadOnlyList<MailRow> Rows, MailCounts Counts) MailRows(DateTimeOffset seenSince, HandledSet? handled = null, DeepWindow? deep = null)
    {
        using var c = _db.Connect();
        var rows = c.Query(
            $"""
            SELECT t.*, v.needs_reply, v.why, v.for_message
            FROM email_thread t LEFT JOIN verdict v ON v.source = 'mail' AND v.item_key = t.thread_id
            WHERE {SeenClause} AND t.category IS NOT NULL
            """,
            SeenArgs(seenSince, deep)).ToList();

        var result = new List<MailRow>();
        int owed = 0, reading = 0, quiet = 0, handledCount = 0;
        foreach (var r in rows)
        {
            // Marked handled and nobody has written since: off the tab until someone does.
            if (handled?.CoversEmail((string)r.thread_id, DocketDatabase.FromIso((string?)r.waiting_since_utc)) == true)
            {
                handledCount++;
                continue;
            }

            var category = (string)r.category;
            string? state = null;
            string? why = null;
            if (category == nameof(MailCategory.Draft))
            {
                state = "Draft";
            }
            else if (category == nameof(MailCategory.Open))
            {
                var current = r.for_message is string f && f == (string?)r.read_message_id;
                if (!current)
                {
                    state = "Reading";
                    reading++;
                }
                else if ((long)r.needs_reply != 0)
                {
                    state = "Owed";
                    why = (string?)r.why;
                    owed++;
                }
                else
                {
                    quiet++;
                }
            }
            else
            {
                quiet++;
            }

            if (state is not null)
            {
                result.Add(new MailRow(
                    (string)r.thread_id,
                    state,
                    (string?)r.waiting_on ?? "",
                    (string?)r.subject ?? "(no subject)",
                    (string?)r.snippet ?? "",
                    DocketDatabase.FromIso((string?)r.waiting_since_utc),
                    why,
                    r.unread is long u && u != 0,
                    r.replied_earlier is long re && re != 0));
            }
        }

        var ordered = result
            .OrderBy(r => r.State == "Draft" ? 0 : r.State == "Owed" ? 1 : 2)
            .ThenBy(r => r.WaitingSince ?? DateTimeOffset.MaxValue)
            .ToList();
        return (ordered, new MailCounts(owed, reading, quiet, handledCount));
    }

    /// <summary>Open threads whose newest message Claude has not judged, newest first.</summary>
    public IReadOnlyList<TriageItem> MailToTriage(DocketConfig config, DateTimeOffset seenSince, int max, HandledSet? handled = null, DeepWindow? deep = null)
    {
        using var c = _db.Connect();
        var ids = c.Query<(string ThreadId, string ReadId, string? Since)>(
            $"""
            SELECT t.thread_id, t.read_message_id, t.waiting_since_utc FROM email_thread t
            LEFT JOIN verdict v ON v.source = 'mail' AND v.item_key = t.thread_id
            WHERE t.category = 'Open' AND {SeenClause} AND t.read_message_id IS NOT NULL
              AND (v.for_message IS NULL OR v.for_message <> t.read_message_id)
            ORDER BY t.waiting_since_utc DESC
            """,
            SeenArgs(seenSince, deep))
            .Where(i => handled?.CoversEmail(i.ThreadId, DocketDatabase.FromIso(i.Since)) != true) // never pay to judge what he handled
            .Take(max)
            .ToList();

        return [.. ids.Select(i => new TriageItem("mail", i.ThreadId, i.ReadId, MailRules.TriageTranscript(LoadMessages(c, null, i.ThreadId), config)))];
    }

    /// <summary>Seen by the live sweeps, or by the deep sweep and older than the live window.</summary>
    private const string SeenClause =
        "(t.seen_utc >= @since OR (@deepSince IS NOT NULL AND t.seen_utc >= @deepSince AND t.waiting_since_utc < @deepOlderThan))";

    private static object SeenArgs(DateTimeOffset since, DeepWindow? deep) => new
    {
        since = DocketDatabase.Iso(since),
        deepSince = deep is { } d ? DocketDatabase.Iso(d.SeenSince) : null,
        deepOlderThan = deep is { } o ? DocketDatabase.Iso(o.OlderThan) : null,
    };

    /// <summary>Mike's own recent emails, for a draft's voice: the new text of each, without quoted history.</summary>
    public IReadOnlyList<string> RecentFromMe(DocketConfig config, int max)
    {
        using var c = _db.Connect();
        return
        [
            .. c.Query<(string Sender, string? Body)>("SELECT sender, body FROM email_message WHERE body IS NOT NULL ORDER BY date_utc DESC LIMIT 300")
                .Where(m => config.Owner.IsMe(m.Sender))
                .Select(m => MailText.SplitQuoted(m.Body).Message)
                .Where(t => t.Length is > 40 and < 1500)
                .Take(max),
        ];
    }

    /// <summary>Which of <paramref name="threadIds"/> the cache holds (whatever their state).</summary>
    public IReadOnlySet<string> KnownThreads(IEnumerable<string> threadIds)
    {
        var ids = threadIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        using var c = _db.Connect();
        return c.Query<string>("SELECT thread_id FROM email_thread WHERE thread_id IN @ids", new { ids }).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>A thread's messages, oldest first, for reading in the app.</summary>
    public IReadOnlyList<MailMessage> ThreadMessages(string threadId)
    {
        using var c = _db.Connect();
        return LoadMessages(c, null, threadId);
    }

    internal static IReadOnlyList<MailMessage> LoadMessages(SqliteConnection c, SqliteTransaction? tx, string threadId) =>
    [
        .. c.Query("SELECT * FROM email_message WHERE thread_id = @threadId ORDER BY date_utc", new { threadId }, tx)
            .Select(r => new MailMessage(
                (string)r.message_id,
                (string)r.thread_id,
                (string)r.sender,
                JsonSerializer.Deserialize<string[]>((string)r.to_list) ?? [],
                JsonSerializer.Deserialize<string[]>((string)r.cc_list) ?? [],
                DocketDatabase.FromIso((string?)r.date_utc),
                JsonSerializer.Deserialize<string[]>((string)r.labels) ?? [],
                (string?)r.subject,
                (string?)r.snippet,
                (string?)r.body)),
    ];

    // ---- slack --------------------------------------------------------------------

    public IReadOnlyList<SlackConversation> SlackConversations(DateTimeOffset since)
    {
        using var c = _db.Connect();
        var messages = c.Query(
                "SELECT * FROM slack_message WHERE conversation_key IN (SELECT conversation_key FROM slack_message WHERE ts_value >= @since)",
                new { since = (double)since.ToUnixTimeSeconds() })
            .Select(r => new SlackMessage(
                (string)r.channel_id,
                (string)r.channel_label,
                (string)r.participants,
                (string)r.from_id,
                (string)r.from_name,
                (string)r.ts,
                (string?)r.thread_ts,
                (string?)r.permalink,
                (string)r.text));
        return SlackRules.Group(messages);
    }

    /// <summary>One conversation's messages, oldest first, for reading in the app.</summary>
    public SlackConversation? Conversation(string key)
    {
        using var c = _db.Connect();
        // A thread's first message is stored with the channel (search gives it no thread); it is
        // read with its thread, as SlackRules.Group places it.
        var parts = key.Split('~', 2);
        var messages = c.Query(
                "SELECT * FROM slack_message WHERE conversation_key = @key OR (channel_id = @channel AND ts = @ts)",
                new { key, channel = parts[0], ts = parts.Length == 2 ? parts[1] : "" })
            .Select(r => new SlackMessage(
                (string)r.channel_id,
                (string)r.channel_label,
                (string)r.participants,
                (string)r.from_id,
                (string)r.from_name,
                (string)r.ts,
                (string?)r.thread_ts,
                (string?)r.permalink,
                (string)r.text));
        var conversations = SlackRules.Group(messages);
        return conversations.FirstOrDefault(x => x.Key == key) ?? conversations.FirstOrDefault();
    }

    /// <summary>The Slack tab: conversations waiting on him that Claude says need a reply, oldest first.</summary>
    public IReadOnlyList<SlackRow> SlackRows(DocketConfig config, DateTimeOffset since, HandledSet? handled = null)
    {
        var me = config.Owner.SlackUserId;
        var verdicts = Verdicts("slack");
        var rows = new List<SlackRow>();
        foreach (var conv in SlackRules.WaitingOn(SlackConversations(since), me).Where(c => c.Last.When >= since && handled?.CoversSlack(c) != true))
        {
            var last = conv.Last;
            string state;
            string? why = null;
            if (verdicts.TryGetValue(conv.Key, out var v) && v.ForMessage == last.Ts)
            {
                if (!v.NeedsReply)
                {
                    continue;
                }

                state = "Owed";
                why = v.Why;
            }
            else
            {
                state = "Reading";
            }

            var where = SlackRules.Where(last, config.Owner.Name);
            var link = conv.Messages.LastOrDefault(m => m.Permalink is not null)?.Permalink;
            rows.Add(new SlackRow(conv.Key, state, last.FromName, where, last.IsDm, last.Text, last.When, why, link, last.Ts));
        }

        return [.. rows.OrderBy(r => r.State == "Owed" ? 0 : 1).ThenBy(r => r.When)];
    }

    public IReadOnlyList<TriageItem> SlackToTriage(DocketConfig config, DateTimeOffset since, int max, HandledSet? handled = null)
    {
        var me = config.Owner.SlackUserId;
        var verdicts = Verdicts("slack");
        return
        [
            .. SlackRules.WaitingOn(SlackConversations(since), me)
                .Where(c => c.Last.When >= since && handled?.CoversSlack(c) != true)
                .Where(c => !(verdicts.TryGetValue(c.Key, out var v) && v.ForMessage == c.Last.Ts))
                .OrderByDescending(c => c.Last.TsValue)
                .Take(max)
                .Select(c => new TriageItem(
                    "slack",
                    c.Key,
                    c.Last.Ts,
                    SlackRules.TriageTranscript(c, me, SlackRules.Where(c.Last, config.Owner.Name)))),
        ];
    }

    // ---- verdicts, watermarks, runs ---------------------------------------------

    public void RecordVerdict(string source, string key, string forMessage, bool needsReply, string why)
    {
        using var c = _db.Connect();
        c.Execute(
            """
            INSERT OR REPLACE INTO verdict (source, item_key, for_message, needs_reply, why, judged_utc)
            VALUES (@source, @key, @forMessage, @needsReply, @why, @now)
            """,
            new { source, key, forMessage, needsReply, why = why.Length > 120 ? why[..120] : why, now = DocketDatabase.Iso(DateTimeOffset.UtcNow) });
    }

    /// <summary>The cache's verdicts for a source, as the data repository shares them, with each message's time where known.</summary>
    public IReadOnlyList<Core.Verdicts.SharedVerdict> CachedVerdicts(string source)
    {
        using var c = _db.Connect();
        return
        [
            .. c.Query<(string Key, string ForMessage, long NeedsReply, string Why, string Judged, string? MessageAt)>(
                    """
                    SELECT v.item_key, v.for_message, v.needs_reply, v.why, v.judged_utc, m.date_utc
                    FROM verdict v LEFT JOIN email_message m ON v.source = 'mail' AND m.message_id = v.for_message
                    WHERE v.source = @source
                    """, new { source })
                .Select(v => new Core.Verdicts.SharedVerdict(source, v.Key, v.ForMessage, DocketDatabase.FromIso(v.MessageAt), v.NeedsReply != 0, v.Why,
                    DocketDatabase.FromIso(v.Judged) ?? DateTimeOffset.UnixEpoch, "")),
        ];
    }

    /// <summary>When a mail message was sent, if the cache has it (a Slack ts carries its own time).</summary>
    public DateTimeOffset? MailMessageTime(string messageId)
    {
        using var c = _db.Connect();
        return DocketDatabase.FromIso(c.ExecuteScalar<string?>("SELECT date_utc FROM email_message WHERE message_id = @messageId", new { messageId }));
    }

    /// <summary>Takes in a verdict another machine judged, keeping its judged time.</summary>
    public void ImportVerdict(Core.Verdicts.SharedVerdict v)
    {
        using var c = _db.Connect();
        c.Execute(
            """
            INSERT OR REPLACE INTO verdict (source, item_key, for_message, needs_reply, why, judged_utc)
            VALUES (@source, @key, @forMessage, @needsReply, @why, @at)
            """,
            new { source = v.Source, key = v.Key, forMessage = v.ForMessage, needsReply = v.NeedsReply, why = v.Why, at = DocketDatabase.Iso(v.At) });
    }

    private Dictionary<string, (string ForMessage, bool NeedsReply, string Why)> Verdicts(string source)
    {
        using var c = _db.Connect();
        return c.Query<(string Key, string ForMessage, long NeedsReply, string Why)>(
                "SELECT item_key, for_message, needs_reply, why FROM verdict WHERE source = @source", new { source })
            .ToDictionary(v => v.Key, v => (v.ForMessage, v.NeedsReply != 0, v.Why));
    }

    public string? Watermark(string source, string scope)
    {
        using var c = _db.Connect();
        return c.ExecuteScalar<string?>("SELECT value FROM watermark WHERE source = @source AND scope = @scope", new { source, scope });
    }

    public void SetWatermark(string source, string scope, string value)
    {
        using var c = _db.Connect();
        c.Execute("INSERT OR REPLACE INTO watermark (source, scope, value) VALUES (@source, @scope, @value)", new { source, scope, value });
    }

    public void StartRun(string id, string job, DateTimeOffset at)
    {
        using var c = _db.Connect();
        c.Execute("INSERT INTO job_run (id, job, started_utc) VALUES (@id, @job, @at)", new { id, job, at = DocketDatabase.Iso(at) });
    }

    public void FinishRun(string id, string? sessionId, string outcome, string? detail, double? costUsd)
    {
        using var c = _db.Connect();
        c.Execute(
            "UPDATE job_run SET session_id = @sessionId, ended_utc = @now, outcome = @outcome, detail = @detail, cost_usd = @costUsd WHERE id = @id",
            new { id, sessionId, now = DocketDatabase.Iso(DateTimeOffset.UtcNow), outcome, detail, costUsd });
    }

    /// <summary>When <paramref name="job"/> last finished well, for the status bar.</summary>
    public DateTimeOffset? LastSuccess(string job)
    {
        using var c = _db.Connect();
        return DocketDatabase.FromIso(c.ExecuteScalar<string?>(
            "SELECT MAX(ended_utc) FROM job_run WHERE job = @job AND outcome = 'ok'", new { job }));
    }

    /// <summary>How long a raw capture is kept: long enough to replay a parser fix, no longer.</summary>
    public static readonly TimeSpan CaptureLifetime = TimeSpan.FromDays(14);

    /// <summary>
    /// Removes raw captures that are more than 14 days old or superseded, and gives the space back
    /// to the disk. Returns how many were removed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A thread read or a drafts list is superseded when a later capture of the same call (the
    /// same tool with the same input) parsed. Threads are read again every 10 to 30 minutes, and
    /// each read stored the whole thread, so two weeks of captures held about 66,000 reads of 530
    /// threads: 1.8 GB of a 2 GB cache (December 2026). Those two replace what an earlier capture
    /// stored (a thread's messages, the whole drafts list), so replaying the newest gives the same
    /// result. Searches do not: a Slack or Gmail search is bounded and newest first, applying one
    /// only adds rows, and a later one can leave out a message an earlier one stored, so its
    /// capture is the only source for replaying a parser fix over that message. Calendar lists
    /// replace their window only when the answer was a single page, so they are kept too. A
    /// capture that failed to parse is kept for its 14 days whatever came after: that is the one a
    /// parser fix is for.
    /// </para>
    /// <para>
    /// Deleted rows only free pages inside the file. The cache is switched to incremental
    /// auto-vacuum once, with a VACUUM (which rewrites only what is left, so it is quick once the
    /// superseded captures are gone), and from then on each purge returns the free pages.
    /// </para>
    /// </remarks>
    public int PurgeCaptures(DateTimeOffset now)
    {
        using var c = _db.Connect();
        var ids = c.Query<long>(
            """
            SELECT id FROM raw_capture
            WHERE captured_utc < @cutoff
               OR (error IS NULL AND parsed_utc IS NOT NULL AND tool_name IN @replacing
                   AND id NOT IN (SELECT MAX(id) FROM raw_capture WHERE error IS NULL AND tool_name IN @replacing GROUP BY tool_name, tool_input))
            """,
            new { cutoff = DocketDatabase.Iso(now - CaptureLifetime), replacing = ReplacingTools }).ToList();

        // In small batches, each its own transaction: the first purge of a grown cache removed
        // 77,000 captures, and as one statement it held the write lock for 89 seconds, long enough
        // for a draft saved meanwhile to give up (busy_timeout is 5 seconds).
        var removed = 0;
        foreach (var batch in ids.Chunk(PurgeBatch))
        {
            removed += c.Execute("DELETE FROM raw_capture WHERE id IN @batch", new { batch });
        }

        _db.Reclaim(c);
        return removed;
    }

    /// <summary>Tools whose result replaces what an earlier call with the same input stored.</summary>
    private static readonly string[] ReplacingTools = [ConnectorTools.GetThread, ConnectorTools.ListDrafts];

    /// <summary>How many captures one purge transaction deletes.</summary>
    internal const int PurgeBatch = 200;
}
