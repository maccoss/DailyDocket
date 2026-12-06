
namespace DailyDocket.Core.Todos;

/// <summary>
/// Merges a to-do or Handled file that two computers changed before either synced, so the sync
/// can carry on instead of setting this computer's version aside.
/// </summary>
/// <remarks>
/// <para>
/// Every to-do file carries <c>updated</c> and <c>updatedOn</c>, which change on every edit, so git
/// saw any two edits of one task as a conflict, even a move on one computer and Done on the other.
/// Each one put up "set aside" for something nobody had to decide (December 2026, Mike: "a couple
/// of errors when two computers have updated the todo"). Merged field by field instead, a change
/// made on one side only always survives, and only a field both sides changed differently needs a
/// rule: the later edit wins, as the design's "later wins" said, and notes keep both texts.
/// </para>
/// <para>
/// Pure text in, text out, so the rules are tested without git. <see cref="Sync.DataSync"/> calls
/// it while a rebase is stopped, with git's three stages of the file.
/// </para>
/// </remarks>
public static class RepositoryMerge
{
    /// <summary>The outcome: <paramref name="Text"/> is the file to keep, or null when it is deleted.</summary>
    public sealed record Result(string? Text);

    /// <summary>Whether this file is one <see cref="Merge"/> knows how to merge.</summary>
    public static bool CanMerge(string path)
    {
        var p = path.Replace('\\', '/');
        return (p.StartsWith("todos/", StringComparison.Ordinal) && p.EndsWith(".md", StringComparison.Ordinal))
            || (p.StartsWith("handled/", StringComparison.Ordinal) && p.EndsWith(".yaml", StringComparison.Ordinal));
    }

    /// <summary>
    /// The merged file, or null when it cannot be merged (a version hand-edited into something the
    /// app cannot read), which leaves the caller to set this machine's version aside. A file the
    /// app would skip on loading is never the result: it would vanish from the list with no
    /// banner (code review, December 2026).
    /// </summary>
    /// <param name="path">The file's path in the repository, with forward slashes.</param>
    /// <param name="common">The version both started from; null when both added it.</param>
    /// <param name="remote">The version already on GitHub; null when it was deleted there.</param>
    /// <param name="local">This computer's version; null when it was deleted here.</param>
    public static Result? Merge(string path, string? common, string? remote, string? local)
    {
        var p = path.Replace('\\', '/');
        var todo = p.StartsWith("todos/", StringComparison.Ordinal);
        var name = Path.GetFileNameWithoutExtension(p);

        // Deleted on one side and changed on the other: the changed one stays. Deleting it again
        // costs a click; losing an edit made on the other computer cannot be undone.
        if (remote is null || local is null)
        {
            if (remote is null && local is null)
            {
                return new Result(null);
            }

            var kept = remote ?? local!;
            var readable = todo ? DataRepository.Parse(name, kept) is not null : HandledAt(kept) is not null;
            return readable ? new Result(kept) : null;
        }

        return todo ? MergeTodo(name, common, remote, local) : MergeHandled(remote, local);
    }

    private static Result? MergeTodo(string id, string? commonText, string remoteText, string localText)
    {
        if (DataRepository.Parse(id, remoteText) is not { } r || DataRepository.Parse(id, localText) is not { } l)
        {
            return null;
        }

        // With no common version (both added the same id, which new ids make all but impossible),
        // every field differs and the later edit takes each. A common version that cannot be read
        // is another matter: without it a change made on one side only would look like a clash and
        // could lose to the other side's unchanged value, so the file is not merged.
        TodoItem? c = null;
        if (commonText is not null && (c = DataRepository.Parse(id, commonText)) is null)
        {
            return null;
        }

        var localLater = l.Updated > r.Updated;
        var later = localLater ? l : r;

        T Pick<T>(Func<TodoItem, T> field, IEqualityComparer<T>? eq = null)
        {
            eq ??= EqualityComparer<T>.Default;
            var rv = field(r);
            var lv = field(l);
            if (c is null)
            {
                return eq.Equals(rv, lv) ? rv : field(later);
            }

            var cv = field(c);
            return eq.Equals(lv, cv) ? rv
                : eq.Equals(rv, cv) ? lv
                : eq.Equals(rv, lv) ? rv
                : field(later);
        }

        // Done and when it was done move together, so the time always belongs to the state shown.
        var done = Pick(t => (t.Done, t.DoneAt));
        var merged = later with
        {
            Title = Pick(t => t.Title),
            Notes = MergeNotes(c?.Notes, r, l, localLater),
            Due = Pick(t => t.Due),
            Tags = Pick(t => t.Tags, TagsComparer.Instance),
            Rank = Pick(t => t.Rank),
            Done = done.Done,
            DoneAt = done.DoneAt,
            Source = Pick(t => t.Source),
            CreatedAt = r.CreatedAt <= l.CreatedAt ? r.CreatedAt : l.CreatedAt,
        };

        return new Result(DataRepository.Format(merged));
    }

    /// <summary>
    /// Notes changed differently on both computers: neither text is dropped. When one already
    /// holds every line of the other, in order and whole (a line added at the end), it is the
    /// merged text; otherwise the later edit's notes come first and the other's follow, under a
    /// line naming its computer.
    /// </summary>
    /// <remarks>
    /// Whole lines, not substrings: "send the draft." is inside "Do not send the draft.", and
    /// matching text would have kept one instruction and dropped its opposite (code review,
    /// December 2026).
    /// </remarks>
    private static string MergeNotes(string? common, TodoItem r, TodoItem l, bool localLater)
    {
        var rn = r.Notes.Trim();
        var ln = l.Notes.Trim();
        if (string.Equals(rn, ln, StringComparison.Ordinal))
        {
            return rn;
        }

        if (common is not null)
        {
            var cn = common.Trim();
            if (string.Equals(ln, cn, StringComparison.Ordinal))
            {
                return rn;
            }

            if (string.Equals(rn, cn, StringComparison.Ordinal))
            {
                return ln;
            }
        }

        if (ln.Length == 0 || HoldsLines(rn, ln))
        {
            return rn;
        }

        if (rn.Length == 0 || HoldsLines(ln, rn))
        {
            return ln;
        }

        var (first, second) = localLater ? (l, r) : (r, l);
        var machine = second.UpdatedOn.Length > 0 ? second.UpdatedOn : "the other computer";
        return $"{first.Notes.Trim()}\n\n(Also written on {machine}:)\n{second.Notes.Trim()}";
    }

    /// <summary>Whether <paramref name="whole"/> has every line of <paramref name="part"/>, together and in order.</summary>
    internal static bool HoldsLines(string whole, string part)
    {
        static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(x => x.TrimEnd()).ToArray();

        var w = Lines(whole);
        var p = Lines(part);
        for (var start = 0; start + p.Length <= w.Length; start++)
        {
            if (w.AsSpan(start, p.Length).SequenceEqual(p))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A conversation marked Handled on both computers: the mark made later stands. Either is a
    /// Handled mark; the later one covers what he had seen most recently. Only a mark the app can
    /// read is chosen: one it would skip on loading would quietly unmark the conversation.
    /// </summary>
    private static Result? MergeHandled(string remote, string local) =>
        (HandledAt(remote), HandledAt(local)) switch
        {
            (null, null) => null,
            (null, _) => new Result(local),
            (_, null) => new Result(remote),
            var (r, l) => new Result(l > r ? local : remote),
        };

    /// <summary>When a Handled mark was made, or null when the app cannot read the mark.</summary>
    private static DateTimeOffset? HandledAt(string text) =>
        DataRepository.ParseHandled("", "", text.Replace("\r\n", "\n", StringComparison.Ordinal))?.At;

    private sealed class TagsComparer : IEqualityComparer<IReadOnlyList<string>>
    {
        public static readonly TagsComparer Instance = new();

        public bool Equals(IReadOnlyList<string>? x, IReadOnlyList<string>? y) =>
            (x ?? []).SequenceEqual(y ?? [], StringComparer.Ordinal);

        public int GetHashCode(IReadOnlyList<string> obj) => obj.Count;
    }
}
