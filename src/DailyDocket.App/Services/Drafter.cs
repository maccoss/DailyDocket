using System.Net.NetworkInformation;
using DailyDocket.Core.Configuration;
using DailyDocket.Core.Drafting;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.Jobs;
using DailyDocket.Core.LocalModel;
using DailyDocket.Data;

namespace DailyDocket.App.Services;

/// <summary>A draft for the reply box, and who wrote it.</summary>
/// <param name="Text">The draft, after the house style and Defuse.</param>
/// <param name="Guide">The title of the reply guide it followed, if any.</param>
/// <param name="Route">Claude or the local model, and why the local model when it stood in.</param>
public sealed record Draft(string Text, string? Guide, DraftRoute Route);

/// <summary>
/// Drafts a reply: the conversation from the cache in, draft text out. Claude writes it when it can;
/// the local model (llama-server) when Claude cannot, or when Mike asks for it.
/// </summary>
public sealed class Drafter
{
    private readonly JobRunner _runner;
    private readonly Store _store;
    private readonly ConfigSource _config;
    private readonly AppSettings _settings;
    private readonly Core.Todos.DataRepository _repository;
    private readonly LlamaServer _server;

    public Drafter(JobRunner runner, Store store, ConfigSource config, AppSettings settings, Core.Todos.DataRepository repository, LlamaServer server)
    {
        _runner = runner;
        _store = store;
        _config = config;
        _settings = settings;
        _repository = repository;
        _server = server;
    }

    /// <summary>Whether the local model can be used now, and if not, why.</summary>
    public LocalModelChoice LocalModel => LocalModelSetup.Resolve(_settings);

    /// <summary>Claude's suggested task for a message: the artifact's capture brief.</summary>
    public async Task<TaskSuggestion> SuggestTaskAsync(string conversation, IReadOnlyList<string> knownTags, CancellationToken cancellationToken)
    {
        if (!NetworkInterface.GetIsNetworkAvailable())
        {
            throw new InvalidOperationException("Claude's help needs a connection. Fill in the task yourself, or try again when you are online.");
        }

        var config = _config.Get();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _config.Zone).DateTime);
        var outcome = await _runner.RunAsync(CapturePlans.Capture(config, conversation, knownTags, today, _settings.PullModel), cancellationToken).ConfigureAwait(false);
        return (outcome.Ok ? CapturePlans.Parse(outcome.FinalText, today, knownTags) : null)
            ?? throw new InvalidOperationException(outcome.Detail ?? "Claude did not suggest a task. Fill it in yourself, or try again.");
    }

    /// <summary>The reply guides: config/replies/*.md in the data repository.</summary>
    public string GuideFolder => Path.Combine(_repository.Root, "config", "replies");

    /// <summary>Returns the draft, or throws <see cref="InvalidOperationException"/> with a message for the user.</summary>
    /// <param name="localOnly">Draft locally: use the local model even when Claude could help.</param>
    /// <param name="progress">What to show while the local model starts and writes.</param>
    public async Task<Draft> DraftAsync(bool isEmail, string conversation, string? guidance, bool localOnly, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var guide = ReplyGuide.Choose(ReplyGuide.Load(GuideFolder), conversation);
        var now = DateTimeOffset.UtcNow;
        var limited = _runner.Limit.IsLimited(now) ? _runner.Limit.Describe(now, _config.Zone) : null;
        var route = DraftRouting.Choose(localOnly, NetworkInterface.GetIsNetworkAvailable(), limited, LocalModel);

        var config = _config.Get();
        string text;
        if (route.Writer == DraftWriter.Claude)
        {
            progress?.Report("Claude is drafting...");
            var examples = isEmail ? _store.RecentFromMe(config, 4) : [];
            var outcome = await _runner.RunAsync(DraftPlans.Draft(config, isEmail, conversation, examples, guidance, _settings.JudgmentModel, guide), cancellationToken).ConfigureAwait(false);
            if (!outcome.Ok || string.IsNullOrWhiteSpace(outcome.FinalText))
            {
                throw new InvalidOperationException(outcome.Detail ?? "Claude did not return a draft. Try again.");
            }

            text = outcome.FinalText;
        }
        else
        {
            var start = LocalModel.Start ?? throw new InvalidOperationException(LocalModel.Problem);
            var examples = isEmail ? _store.RecentFromMe(config, LocalDrafts.StyleExamples) : [];
            var prompt = DraftPlans.Prompt(config, isEmail, LocalDrafts.Fit(conversation), examples, guidance, guide);
            text = await _server.CompleteAsync(start, prompt, LocalDrafts.MaxReplyTokens, progress, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException("The local model returned an empty draft. Try again.");
            }
        }

        // Whoever wrote it, the house style and Defuse apply: a local model is easier to steer with
        // a planted link than Claude (the 9B in December 2026 put one in its draft).
        return new Draft(DraftPlans.Defuse(DraftPlans.HouseStyle(text), conversation + "\n" + guide?.Text), guide?.Title, route);
    }
}
