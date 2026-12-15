using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DailyDocket.Hook;

/// <summary>
/// PreToolUse on every send tool: only a claimed call goes through, once, and what goes through is
/// the claimed input itself, never what Claude typed.
/// </summary>
/// <remarks>
/// <para>The claims file is a JSON array written by the app for one Send run:
/// <c>[{"id": "&lt;outbox id&gt;", "tool_name": "...", "tool_input": {...}}]</c>. A call is for a
/// claim when its tool name is the same. The guard then allows it with the claim's input as
/// <c>updatedInput</c>, so the connector receives exactly what the app claimed: every recipient,
/// thread id and byte of the body. Each claim is used once; a second call is denied, so Claude
/// cannot send a message twice.</para>
/// <para>It used to compare Claude's input with the claim and deny any difference. That held the
/// text exactly, but Haiku had to retype every argument, and some calendar event ids (invitations
/// from Outlook) are about 200 characters of repeating base32: one slipped character and the RSVP
/// was refused (December 2026, on Skiddaw). Replacing the input is stricter than comparing it:
/// whatever Claude was told or typed, only the claimed call reaches the connector. Checked live
/// in December 2026: under dontAsk, with the tool off the allowlist, an allow with updatedInput
/// runs the tool with the replaced input, and the PostToolUse capture sees the replaced input.</para>
/// <para>Comparing (or replacing) the whole input rather than chosen fields means a field we did
/// not think of (a bcc, an attachment) cannot slip through.</para>
/// </remarks>
internal static class SendGuard
{
    /// <summary>
    /// The hook's stdout: an allow carrying the claimed input for a claimed tool, else a deny. The
    /// send tool is deliberately not on the run's allowlist, so only this allow lets it run: if the
    /// guard crashes, times out or cannot start (which Claude Code treats as non-blocking),
    /// permission mode dontAsk refuses the call instead of letting it through unchecked.
    /// </summary>
    public static string Decide(string input, string claimsPath)
    {
        var call = JsonNode.Parse(input) ?? throw new JsonException("The hook input is empty.");
        var toolName = call["tool_name"]?.GetValue<string>() ?? throw new JsonException("The hook input has no tool_name.");
        var toolInput = Canonical(call["tool_input"]);

        if (!File.Exists(claimsPath))
        {
            return Deny($"no outbox item is claimed in this run, so {toolName} is not allowed.");
        }

        var claims = JsonNode.Parse(File.ReadAllText(claimsPath)) as JsonArray
            ?? throw new JsonException("The claims file is not a JSON array.");

        var forTool = claims.OfType<JsonObject>()
            .Where(c => c["id"]?.GetValue<string>() is not null
                && c["tool_input"] is JsonObject
                && string.Equals(c["tool_name"]?.GetValue<string>(), toolName, StringComparison.Ordinal))
            .ToList();

        // The claim whose input Claude copied exactly; failing that, the only claim for this tool.
        // With two claims for one tool and an input matching neither, which one Claude meant is a
        // guess, so nothing goes. (A Send run claims one item; the need-reply label run claims one
        // call per thread, each with its own thread id, so Claude's copy matches exactly one.)
        var claim = forTool.FirstOrDefault(c => string.Equals(Canonical(c["tool_input"]), toolInput, StringComparison.Ordinal))
            ?? (forTool.Count == 1 ? forTool[0] : null);
        if (claim is null)
        {
            return Deny($"this {toolName} call does not match any claimed outbox item "
                + $"(input hash {Hash(toolInput)}). Send only the claimed items, unchanged.");
        }

        var id = claim["id"]!.GetValue<string>();

        // Claude Code runs the hooks of parallel tool calls at the same time, so reading a list
        // of used ids and appending later would let two calls both pass. Creating the marker file
        // is the claim: the file system lets exactly one CreateNew succeed.
        try
        {
            using (new FileStream(UsedMarker(claimsPath, id), FileMode.CreateNew, FileAccess.Write))
            {
            }
        }
        catch (IOException) when (File.Exists(UsedMarker(claimsPath, id)))
        {
            return Deny($"outbox item {id} has already been sent in this run.");
        }

        return Allow((JsonObject)claim["tool_input"]!.DeepClone(), replaced: !string.Equals(Canonical(claim["tool_input"]), toolInput, StringComparison.Ordinal));
    }

    /// <summary>The JSON with object keys sorted, compact, so key order cannot cause a mismatch.</summary>
    internal static string Canonical(JsonNode? node) => Sorted(node)?.ToJsonString() ?? "null";

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Sorted).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    /// <summary>
    /// The marker that an outbox item's call was let through. The id is hashed so whatever it holds
    /// cannot make a path; the app looks for any <c>claims.json.used.*</c> to know a call went ahead.
    /// </summary>
    internal static string UsedMarker(string claimsPath, string id) => $"{claimsPath}.used.{Hash(id)}";

    private static string Allow(JsonObject claimedInput, bool replaced) => new JsonObject
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = "PreToolUse",
            ["permissionDecision"] = "allow",
            ["permissionDecisionReason"] = replaced
                ? "DailyDocket send guard: sent as the claimed outbox item, with its exact arguments in place of the ones typed."
                : "DailyDocket send guard: matches a claimed outbox item.",
            ["updatedInput"] = claimedInput,
        },
    }.ToJsonString();

    private static string Deny(string reason) => new JsonObject
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = "PreToolUse",
            ["permissionDecision"] = "deny",
            ["permissionDecisionReason"] = $"DailyDocket send guard: {reason}",
        },
    }.ToJsonString();

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
}
