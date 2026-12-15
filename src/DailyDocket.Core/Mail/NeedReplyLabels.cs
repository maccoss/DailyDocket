using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DailyDocket.Core.Capture;
using DailyDocket.Core.Jobs;

namespace DailyDocket.Core.Mail;

/// <summary>Threads to label and to unlabel in one run.</summary>
public sealed record LabelChanges(IReadOnlyList<string> Add, IReadOnlyList<string> Remove)
{
    public static readonly LabelChanges None = new([], []);

    public bool IsEmpty => Add.Count == 0 && Remove.Count == 0;
}

/// <summary>
/// Keeps a Gmail label (MailConfig.NeedReplyLabel, the red "Need Action/Reply" in Mike's UW Gmail)
/// on the threads the Email tab says he owes a reply, so they stand out in Gmail too. The label is
/// only added: the thread stays in the inbox and keeps its other labels. Once he replies, marks it
/// Handled, or Claude judges it needs no reply, the next sync takes the label off (December 2026,
/// Mike).
/// </summary>
/// <remarks>
/// <para>
/// Which threads carry the label is kept in the data repository (<c>labels/need-reply/</c>, one
/// empty-ish file per thread id), not read back from Gmail: a pull reads a thread again only when
/// something new arrives, so the cache would not see a label just added. Sharing it through git
/// also keeps four computers from each labeling the same threads. Only threads in this set are
/// ever unlabeled, so a label Mike puts on by hand in Gmail stays.
/// </para>
/// <para>
/// The changes are made by a writer run that sees thread ids and nothing else, with every call
/// claimed for the send guard (readers cannot send; senders cannot read). One run makes all of a
/// sync's changes, up to <see cref="MaxCallsPerRun"/>, rather than one outbox item and run per
/// thread: a first sync may have dozens to label.
/// </para>
/// </remarks>
public static partial class NeedReplyLabels
{
    public const string Job = "label";

    /// <summary>The most label changes one run makes; the rest wait for the next sync.</summary>
    public const int MaxCallsPerRun = 20;

    public const string LabelThread = ConnectorTools.Gmail + "label_thread";
    public const string UnlabelThread = ConnectorTools.Gmail + "unlabel_thread";

    private static readonly JsonSerializerOptions Literal = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string FolderIn(string repositoryRoot) => Path.Combine(repositoryRoot, "labels", "need-reply");

    /// <summary>The thread ids this app has labeled, on any computer.</summary>
    public static IReadOnlySet<string> Load(string repositoryRoot)
    {
        var folder = FolderIn(repositoryRoot);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.yaml").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>Records that <paramref name="threadId"/> carries the label. The file says when and where, for anyone reading the repository.</summary>
    public static void Mark(string repositoryRoot, string threadId, DateTimeOffset at, string machine)
    {
        if (!IsThreadId(threadId))
        {
            return;
        }

        var folder = FolderIn(repositoryRoot);
        Directory.CreateDirectory(folder);
        var text = $"labeled: {at.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss'Z'}\nby: {JsonSerializer.Serialize(machine, Literal)}\n";
        File.WriteAllText(Path.Combine(folder, threadId + ".yaml"), text, new UTF8Encoding(false));
    }

    public static void Unmark(string repositoryRoot, string threadId)
    {
        var path = Path.Combine(FolderIn(repositoryRoot), threadId + ".yaml");
        if (IsThreadId(threadId) && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>A Gmail thread id is hexadecimal; anything else never becomes a file name.</summary>
    public static bool IsThreadId(string id) => ThreadIdPattern().IsMatch(id);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ThreadIdPattern();

    /// <summary>
    /// What to change: label every owed thread not yet labeled, and unlabel every labeled thread
    /// the cache knows (<paramref name="known"/>) that is no longer owed. A thread whose newest
    /// message is still being judged ("Reading") or that has an unsent draft keeps its label until
    /// it is judged; a thread the cache does not have is left alone, so a cache that was just
    /// rebuilt cannot strip every label. Removals go first: they are few and they are what Mike
    /// expects to see after replying.
    /// </summary>
    /// <param name="rows">The Email tab's rows: thread id and state (Owed, Reading, Draft).</param>
    public static LabelChanges Plan(IEnumerable<(string ThreadId, string State)> rows, IReadOnlySet<string> labeled, Func<IEnumerable<string>, IReadOnlySet<string>> known, int max = MaxCallsPerRun)
    {
        var listed = rows.Where(r => IsThreadId(r.ThreadId)).ToList();
        var owed = listed.Where(r => r.State == "Owed").Select(r => r.ThreadId).Distinct().ToList();
        var stays = listed.Select(r => r.ThreadId).ToHashSet(StringComparer.Ordinal);

        var gone = labeled.Where(id => !stays.Contains(id)).Order(StringComparer.Ordinal).ToList();
        var knownGone = known(gone);
        var remove = gone.Where(knownGone.Contains).Take(max).ToList();
        var add = owed.Where(id => !labeled.Contains(id)).Take(max - remove.Count).ToList();
        return new LabelChanges(add, remove);
    }

    /// <summary>
    /// The run that makes the changes: Haiku, with only <c>label_thread</c> and <c>unlabel_thread</c>
    /// available, and only through the send guard, which lets each claimed call through once with
    /// its claimed input.
    /// </summary>
    public static JobPlan Run(LabelChanges changes, string labelId, string model)
    {
        var calls = Calls(changes, labelId);
        var lines = string.Join('\n', calls.Select(c => $"{c.Tool} {c.Input.ToJsonString(Literal)}"));
        var prompt =
            $"""
            You are running DailyDocket's label job. Mike asked the app to keep a Gmail label on the threads he owes a reply; your only task is to make these label changes exactly.
            First call ToolSearch once with the query "select:{LabelThread},{UnlabelThread}".
            Then make each of these calls exactly once, with exactly these arguments, copied character for character. They are independent, so you may make several at once:
            {lines}
            If a call is refused or fails, do not try it again with different arguments. When every call has been made, reply with the single word DONE.
            """;

        var claims = new JsonArray([.. calls.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id,
            ["tool_name"] = c.Tool,
            ["tool_input"] = c.Input.DeepClone(),
        })]);

        // Every other write is disallowed, and every read, so nothing the run could see can steer it.
        // The two label tools are not allowlisted either: only the guard's allow lets a call run.
        var disallowed = ConnectorTools.Writes.Where(w => w != LabelThread && w != UnlabelThread)
            .Concat(ConnectorTools.Reads)
            .Concat(ConnectorTools.UnusedConnectors)
            .Concat(ConnectorTools.ReaderDisallowedBuiltIns)
            .ToList();
        return new JobPlan(Job, model, prompt, ["ToolSearch"], disallowed, true, calls.Count + 6, new Dictionary<string, string>())
        {
            Claims = claims.ToJsonString(),
            Receipt = false,
        };
    }

    private static List<(string Id, string Tool, JsonObject Input)> Calls(LabelChanges changes, string labelId)
    {
        JsonObject Input(string threadId) => new() { ["threadId"] = threadId, ["labelIds"] = new JsonArray(labelId) };
        return
        [
            .. changes.Remove.Select(t => ($"unlabel:{t}", UnlabelThread, Input(t))),
            .. changes.Add.Select(t => ($"label:{t}", LabelThread, Input(t))),
        ];
    }

    /// <summary>
    /// The changes that were made, from the run's captures: a capture of a label call for
    /// <paramref name="labelId"/> whose result is not an error. A call the guard refused, or one
    /// that never ran, has no capture, and is tried again at the next sync.
    /// </summary>
    public static LabelChanges Applied(IEnumerable<CapturedCall> captures, string labelId)
    {
        var add = new List<string>();
        var remove = new List<string>();
        foreach (var call in captures)
        {
            var list = call.Tool switch { "label_thread" => add, "unlabel_thread" => remove, _ => null };
            if (list is null || call.Server != "Gmail" || call.InputString("threadId") is not { } threadId || !HasLabel(call.Input, labelId) || IsError(call.ResponseText))
            {
                continue;
            }

            if (!list.Contains(threadId))
            {
                list.Add(threadId);
            }
        }

        return new LabelChanges(add, remove);
    }

    /// <summary>Reads a run's capture files (the capture hook writes one JSON file per call).</summary>
    public static IEnumerable<CapturedCall> ReadCaptures(string? folder)
    {
        if (folder is null || !Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            CapturedCall? call;
            try
            {
                call = CapturedCall.Parse(File.ReadAllText(file), File.GetLastWriteTimeUtc(file));
            }
            catch (JsonException)
            {
                call = null;
            }

            if (call is not null)
            {
                yield return call;
            }
        }
    }

    private static bool HasLabel(JsonElement input, string labelId) =>
        input.ValueKind == JsonValueKind.Object
        && input.TryGetProperty("labelIds", out var ids)
        && ids.ValueKind == JsonValueKind.Array
        && ids.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.String && i.GetString() == labelId);

    /// <summary>An error result: text that says so, or a JSON object with an error field.</summary>
    private static bool IsError(string response)
    {
        var text = response.TrimStart();
        if (text.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return JsonNode.Parse(text) is JsonObject o && o.ContainsKey("error");
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
