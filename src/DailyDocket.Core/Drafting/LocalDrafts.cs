namespace DailyDocket.Core.Drafting;

/// <summary>
/// What the local model is given, which is less than Claude: its context window is small and it
/// reads slowly, so a long thread is cut to its newest part (design, AI help: "text since Mike's
/// last reply, plus 3 to 5 of his own past replies").
/// </summary>
public static class LocalDrafts
{
    /// <summary>
    /// About 6,000 tokens of conversation: with the instructions, style examples and a guide, the
    /// prompt stays well inside the server's 16,384, leaving room for the reply. On the Surface's CPU
    /// the model reads about 150 tokens a second, so this is also about the longest wait worth having.
    /// </summary>
    public const int MaxConversationChars = 24_000;

    /// <summary>Style examples for the local model; each is already cut to 600 characters by the prompt.</summary>
    public const int StyleExamples = 3;

    /// <summary>The longest reply to ask for, in tokens. Drafts in the tests ran 10 to 60 words.</summary>
    public const int MaxReplyTokens = 1000;

    public const string CutNote = "(Earlier messages in this conversation are left out.)";

    /// <summary>
    /// The conversation, cut to its newest <see cref="MaxConversationChars"/> at a line boundary,
    /// with a note saying earlier messages are left out. The conversation is oldest first, so the
    /// end is what needs the answer.
    /// </summary>
    public static string Fit(string conversation, int maxChars = MaxConversationChars)
    {
        if (conversation.Length <= maxChars)
        {
            return conversation;
        }

        var start = conversation.Length - maxChars;
        var lineStart = conversation.IndexOf('\n', start);
        var tail = lineStart >= 0 && lineStart < conversation.Length - 1 ? conversation[(lineStart + 1)..] : conversation[start..];
        return CutNote + "\n\n" + tail;
    }
}
