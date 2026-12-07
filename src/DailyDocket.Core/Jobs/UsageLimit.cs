using System.Globalization;
using System.Text.RegularExpressions;
using DailyDocket.Core.Claude;

namespace DailyDocket.Core.Jobs;

/// <summary>
/// Whether Claude's usage limit is reached, and until when. While it is, no Claude run starts:
/// syncs wait, sends stay queued, and Draft with Claude says why it cannot help.
/// </summary>
/// <remarks>
/// <para>
/// Every <c>claude -p</c> run reports the account's limit (a <see cref="RateLimitNotice"/>), with the
/// time it resets. Once a run is refused, every further run would be refused too until then, and
/// each would put another failure in the banner, so the app stops asking and says once when Claude
/// is back (December 2026, Mike: a local model for "when we overextended the usage of our account").
/// </para>
/// <para>
/// Not saved across a restart: the first run after one is refused again, at no cost, and learns
/// the reset time anew.
/// </para>
/// </remarks>
public sealed partial class UsageLimit
{
    /// <summary>How long to wait when a run says the limit is reached but not when it resets.</summary>
    public static readonly TimeSpan UnknownResetWait = TimeSpan.FromMinutes(30);

    private readonly object _lock = new();
    private DateTimeOffset? _until;
    private string? _window;

    /// <summary>Raised when the limit is reached, on the thread whose run found it.</summary>
    public event Action? Changed;

    /// <summary>When Claude can be used again, or null when it is not limited.</summary>
    public DateTimeOffset? Until(DateTimeOffset now)
    {
        lock (_lock)
        {
            return _until is { } until && now < until ? until : null;
        }
    }

    public bool IsLimited(DateTimeOffset now) => Until(now) is not null;

    /// <summary>Records that the limit is reached until <paramref name="until"/>.</summary>
    public void Reached(DateTimeOffset until, string? window)
    {
        lock (_lock)
        {
            // Two runs refused together report the same time; a later one (the weekly limit behind
            // the five-hour one) wins.
            if (_until is { } current && current >= until)
            {
                return;
            }

            _until = until;
            _window = window;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// When a failed run means the limit is reached: its report said "rejected", or its error said
    /// so in words. Null when the run failed for another reason.
    /// </summary>
    public static DateTimeOffset? Recognize(RateLimitNotice? notice, string? error, DateTimeOffset now)
    {
        var text = error ?? "";
        if (notice is not { Rejected: true } && !LimitWords().IsMatch(text))
        {
            return null;
        }

        // The first usable time wins: the report's, then the one older Claude Code put at the end of
        // its message ("...usage limit reached|1796616000"). A report with no time, or one already
        // past, must not hide a good time in the error (code review, December 2026).
        DateTimeOffset? Usable(DateTimeOffset? at) => at is { } t && t > now ? t : null;
        DateTimeOffset? fromError = EpochSuffix().Match(text) is { Success: true } m
            && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
        return Usable(notice?.ResetsAt) ?? Usable(fromError) ?? now + UnknownResetWait;
    }

    /// <summary>What the banner and a refused run say: which limit, and when Claude is back.</summary>
    public string Describe(DateTimeOffset now, TimeZoneInfo zone)
    {
        DateTimeOffset until;
        string? window;
        lock (_lock)
        {
            if (_until is not { } u || now >= u)
            {
                return "";
            }

            until = u;
            window = _window;
        }

        return Describe(until, window, now, zone);
    }

    internal static string Describe(DateTimeOffset until, string? window, DateTimeOffset now, TimeZoneInfo zone)
    {
        var which = window switch
        {
            "five_hour" => "five-hour usage limit",
            "seven_day" or "seven_day_opus" or "seven_day_sonnet" => "weekly usage limit",
            _ => "usage limit",
        };
        var local = TimeZoneInfo.ConvertTime(until, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var time = local.ToString("h:mm tt", CultureInfo.InvariantCulture);
        var when = local.Date == today ? time
            : local.Date == today.AddDays(1) ? $"tomorrow at {time}"
            : $"{local.ToString("dddd", CultureInfo.InvariantCulture)} at {time}";
        return $"Claude's {which} is reached, so syncing, sending and Draft with Claude are paused until {when}. "
            + "Everything already here still works, and what you send waits in the outbox until then.";
    }

    [GeneratedRegex(@"usage limit|hit your limit|out of extra usage", RegexOptions.IgnoreCase)]
    private static partial Regex LimitWords();

    [GeneratedRegex(@"\|(\d{9,11})\s*$")]
    private static partial Regex EpochSuffix();
}
