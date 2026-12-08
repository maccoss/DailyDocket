using DailyDocket.Core.LocalModel;

namespace DailyDocket.Core.Drafting;

/// <summary>Who writes a draft.</summary>
public enum DraftWriter
{
    Claude,
    Local,
}

/// <summary>Who writes this draft, and why the local model, when it is used in Claude's place.</summary>
/// <param name="Writer">Claude or the local model.</param>
/// <param name="Why">Set when the local model stands in for Claude: "you are offline" and the like, for the note.</param>
public sealed record DraftRoute(DraftWriter Writer, string? Why);

/// <summary>
/// Chooses between Claude and the local model. The Draft button uses Claude whenever it can and the
/// local model when Claude cannot help: offline, or over its usage limit (design, AI help). Draft
/// locally uses the local model whatever the state.
/// </summary>
public static class DraftRouting
{
    public const string Offline = "you are offline";
    public const string OverLimit = "Claude is over its usage limit";

    /// <summary>
    /// The route, or throws <see cref="InvalidOperationException"/> with a message for Mike when
    /// nobody can write the draft.
    /// </summary>
    /// <param name="localOnly">Draft locally was pressed.</param>
    /// <param name="online">Whether the computer has a network.</param>
    /// <param name="claudeLimited">What the usage limit banner says, when Claude is over it; null otherwise.</param>
    /// <param name="local">Whether the local model can be used.</param>
    public static DraftRoute Choose(bool localOnly, bool online, string? claudeLimited, LocalModelChoice local)
    {
        if (localOnly)
        {
            return local.IsReady ? new DraftRoute(DraftWriter.Local, null) : throw new InvalidOperationException(local.Problem);
        }

        if (online && claudeLimited is null)
        {
            return new DraftRoute(DraftWriter.Claude, null);
        }

        if (local.IsReady)
        {
            return new DraftRoute(DraftWriter.Local, online ? OverLimit : Offline);
        }

        // A local model that is set up but broken says what is wrong; one that is off is not news.
        var instead = local.IsOff ? "" : $" The local model cannot stand in: {local.Problem}";
        throw new InvalidOperationException(online
            ? $"{claudeLimited} Write the reply yourself in the meantime.{instead}"
            : $"Drafting with Claude needs a connection. Write the reply yourself, or try again when you are online.{instead}");
    }
}
