using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DailyDocket.App.Services;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.Outbox;
using DailyDocket.Data;

namespace DailyDocket.App.ViewModels;

/// <summary>
/// The reply box under a thread or conversation: recipients, the text (in the view's rich text
/// box), and Send. Everything is saved to the outbox as a draft on every pause, so nothing typed is
/// lost if the app closes, and Send only queues it behind the undo window.
/// </summary>
public sealed partial class ComposeViewModel : ObservableObject
{
    private readonly OutboxStore _outbox;
    private readonly AppSettings _settings;
    private readonly Drafter? _drafter;
    private OutboxItem? _item;
    private Func<string>? _conversation;

    public ComposeViewModel(OutboxStore outbox, AppSettings settings, OutboxKind kind, Drafter? drafter = null)
    {
        _outbox = outbox;
        _settings = settings;
        _drafter = drafter;
        Kind = kind;
    }

    /// <summary>
    /// What the box holds right now, supplied by the view. Saving on a typing pause alone lost the
    /// last second or so of typing when Mike switched threads or closed the app before it fired.
    /// </summary>
    public Func<ComposedText>? CurrentContent { get; set; }

    /// <summary>Saves what is in the box now, if a draft is open: before switching away or closing.</summary>
    public void SaveCurrent()
    {
        if (_item is not null && IsOpen && CurrentContent is { } current)
        {
            SaveDraft(current());
        }
    }

    /// <summary>A draft, as light Markdown, for the view to put in the box.</summary>
    public event Action<string>? DraftReady;

    /// <summary>What Mike wants the reply to say, for a draft (optional).</summary>
    [ObservableProperty]
    public partial string Guidance { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DraftCommand), nameof(DraftLocallyCommand))]
    public partial bool IsDrafting { get; set; }

    /// <summary>Whether a local model is chosen, which shows Draft locally.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DraftLocallyCommand))]
    public partial bool HasLocalModel { get; set; }

    /// <summary>Called when the local model's settings change (the tray menu), and on opening the box.</summary>
    public void RefreshLocalModel() => HasLocalModel = _drafter is not null && !_drafter.LocalModel.IsOff;

    /// <summary>
    /// Asks for a draft of this reply, from the conversation in the cache: Claude's, or the local
    /// model's when Claude cannot help (offline, or over its usage limit). The draft only fills the
    /// box: Mike edits it and presses Send himself, or not.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDraft))]
    private Task DraftAsync() => WriteDraftAsync(localOnly: false);

    /// <summary>Asks the local model for a draft, even when Claude could write it.</summary>
    [RelayCommand(CanExecute = nameof(CanDraftLocally))]
    private Task DraftLocallyAsync() => WriteDraftAsync(localOnly: true);

    private async Task WriteDraftAsync(bool localOnly)
    {
        if (_drafter is null || _conversation is null)
        {
            return;
        }

        IsDrafting = true;
        Note = localOnly ? "The local model is drafting..." : "Drafting...";
        try
        {
            // Progress<T> reports on the thread that made it, the UI thread here.
            var progress = new Progress<string>(message => { if (IsDrafting) { Note = message; } });
            var draft = await _drafter.DraftAsync(IsEmail, _conversation(), Guidance, localOnly, progress, CancellationToken.None);
            DraftReady?.Invoke(draft.Text);
            Note = DraftNote(draft);
        }
        catch (InvalidOperationException e)
        {
            Note = e.Message;
        }
        finally
        {
            IsDrafting = false;
        }
    }

    /// <summary>What the note under the box says once a draft is in it: who wrote it, and why the local model.</summary>
    public static string DraftNote(Draft draft)
    {
        var who = draft.Route.Writer == Core.Drafting.DraftWriter.Claude ? "Claude's draft" : "The local model's draft";
        var why = draft.Route.Why is { } reason ? $" ({reason})" : "";
        var guide = draft.Guide is { } title ? $", following your guide \"{title}\"," : "";
        return $"{who}{why}{guide} is in the box. Read and edit it before sending.";
    }

    private bool CanDraft() => !IsDrafting && _drafter is not null && _conversation is not null;

    private bool CanDraftLocally() => CanDraft() && HasLocalModel;

    /// <summary>Asks the view to show this document (a reopened draft), or an empty one.</summary>
    public event Action<string?>? LoadRequested;

    /// <summary>Raised when an item is queued, so the window can offer Undo.</summary>
    public event Action<OutboxItem>? Queued;

    public OutboxKind Kind { get; }

    public bool IsEmail => Kind == OutboxKind.EmailReply;

    public ObservableCollection<string> To { get; } = [];

    public ObservableCollection<string> Cc { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string NewTo { get; set; } = "";

    [ObservableProperty]
    public partial string NewCc { get; set; } = "";

    [ObservableProperty]
    public partial string Heading { get; set; } = "";

    /// <summary>"Draft saved", or why Send was refused.</summary>
    [ObservableProperty]
    public partial string? Note { get; set; }

    /// <summary>Opens a new reply, or this conversation's existing draft if there is one.</summary>
    public void Open(string target, string? replyTo, string? channel, string subject, string baseMessage, IReadOnlyList<string> to, IReadOnlyList<string> cc, string heading, Func<string>? conversation = null)
    {
        SaveCurrent();
        _conversation = conversation;
        Guidance = "";
        DraftCommand.NotifyCanExecuteChanged();
        RefreshLocalModel();
        var draft = _outbox.ForTarget(target).FirstOrDefault(i => i.Status == OutboxStatus.Draft && i.Kind == Kind);
        _item = draft ?? new OutboxItem(
            Guid.NewGuid().ToString("N"), Kind, OutboxStatus.Draft, target, replyTo, channel, to, cc, subject, baseMessage,
            "", "", "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, AppInfo.MachineName, 0, null, null);

        Reset(To, _item.To);
        Reset(Cc, _item.Cc);
        Heading = draft is null ? heading : "Your draft";
        Note = draft is null ? null : "Reopened your unsent draft.";
        IsOpen = true;
        Serilog.Log.Information("Opened the {Kind} box for {Target} ({Which})", Kind, target, draft is null ? "new reply" : "draft " + draft.Id);
        LoadRequested?.Invoke(draft?.Document);
    }

    /// <summary>Reopens an outbox item (held, failed, or pulled back by Undo) for editing.</summary>
    public void Edit(OutboxItem item, Func<string>? conversation = null)
    {
        SaveCurrent();
        _conversation = conversation;
        DraftCommand.NotifyCanExecuteChanged();
        RefreshLocalModel();
        // A Gmail draft reopened here becomes a reply again: this box sends replies.
        _item = item with { Kind = Kind, Status = OutboxStatus.Draft, SendAfter = null, Problem = null };
        _outbox.Save(_item);
        Reset(To, _item.To);
        Reset(Cc, _item.Cc);
        Heading = "Your draft";
        Note = null;
        IsOpen = true;
        LoadRequested?.Invoke(_item.Document);
    }

    /// <summary>Whether this box is showing a draft for <paramref name="target"/>.</summary>
    public bool IsFor(string target) => IsOpen && _item?.Target == target;

    [RelayCommand]
    private void AddTo() => NewTo = Add(To, NewTo);

    [RelayCommand]
    private void AddCc() => NewCc = Add(Cc, NewCc);

    [RelayCommand]
    private void RemoveTo(string? address)
    {
        if (address is not null)
        {
            To.Remove(address);
        }
    }

    [RelayCommand]
    private void RemoveCc(string? address)
    {
        if (address is not null)
        {
            Cc.Remove(address);
        }
    }

    /// <summary>Saves what is in the box as a draft: called by the view on every typing pause.</summary>
    public void SaveDraft(ComposedText content)
    {
        if (_item is null || (content.IsEmpty && _item.Document.Length == 0))
        {
            return;
        }

        _item = Fill(_item, content) with { Status = OutboxStatus.Draft };
        _outbox.Save(_item);
        Note = $"Draft saved {DateTime.Now:h:mm tt}";
    }

    /// <summary>Queues the reply behind the undo window. Nothing leaves before it passes.</summary>
    public bool Send(ComposedText content)
    {
        // This returned false without a word, and a Slack reply on skiddaw vanished without a row
        // in the outbox or a line in the log (November 2026; how the box got here is not known).
        // The text is still in the box, so say so rather than lose it quietly.
        if (_item is null)
        {
            Serilog.Log.Warning("Send pressed on a {Kind} box that has no reply behind it (open: {Open}); nothing was queued", Kind, IsOpen);
            Note = "This reply was not sent: DailyDocket lost track of which conversation it belongs to. Copy your text, close this box, then press Reply again and paste it.";
            return false;
        }

        // A typed but not yet added address still counts: people expect what they see in the box to be used.
        AddTo();
        AddCc();

        // What is left in a box was not an address. Sending without that person, silently, would
        // be worse than asking: the Note already says which text was not understood.
        if (NewTo.Trim().Length > 0 || NewCc.Trim().Length > 0)
        {
            return false;
        }

        if (content.IsEmpty)
        {
            Note = "Write something before sending.";
            return false;
        }

        if (IsEmail && To.Count == 0)
        {
            Note = "Add at least one recipient.";
            return false;
        }

        var seconds = Math.Max(0, _settings.UndoWindowSeconds);
        var queued = Fill(_item, content) with { Status = OutboxStatus.Queued, SendAfter = DateTimeOffset.UtcNow.AddSeconds(seconds), Problem = null };
        _outbox.Save(queued);
        Serilog.Log.Information("Queued outbox item {Id} ({Kind}) for {Target}, sending in {Seconds} s", queued.Id, queued.Kind, queued.Target, seconds);
        _item = null;
        IsOpen = false;
        Note = null;
        Queued?.Invoke(queued);
        return true;
    }

    /// <summary>
    /// Puts the reply in Gmail's drafts instead of sending it, to finish on the phone or in Gmail
    /// (an attachment, for example). It goes through the outbox like a send, without the undo
    /// window, since nothing reaches anyone.
    /// </summary>
    public bool SaveToGmail(ComposedText content)
    {
        if (_item is null || !IsEmail)
        {
            return false;
        }

        AddTo();
        AddCc();
        if (NewTo.Trim().Length > 0 || NewCc.Trim().Length > 0)
        {
            return false;
        }

        if (content.IsEmpty)
        {
            Note = "Write something before saving it to Gmail.";
            return false;
        }

        var draft = Fill(_item, content) with { Kind = OutboxKind.EmailDraft, Status = OutboxStatus.Queued, SendAfter = DateTimeOffset.UtcNow, Problem = null };
        _outbox.Save(draft);
        _item = null;
        IsOpen = false;
        Note = null;
        Queued?.Invoke(draft);
        return true;
    }

    [RelayCommand]
    private void Discard()
    {
        if (_item is not null && _outbox.Get(_item.Id) is not null)
        {
            _outbox.Delete(_item.Id);
            Serilog.Log.Information("Discarded outbox item {Id} ({Kind}) for {Target}", _item.Id, _item.Kind, _item.Target);
        }

        _item = null;
        IsOpen = false;
        Note = null;
    }

    /// <summary>Closes the box, keeping the draft (it reopens with the conversation).</summary>
    [RelayCommand]
    private void Close()
    {
        SaveCurrent();
        if (_item is not null)
        {
            Serilog.Log.Information("Closed the {Kind} box for {Target}; draft kept: {Kept}", Kind, _item.Target, _outbox.Get(_item.Id) is not null);
        }

        _item = null;
        IsOpen = false;
    }

    private OutboxItem Fill(OutboxItem item, ComposedText content) => item with
    {
        To = [.. To],
        Cc = [.. Cc],
        Document = content.Xaml,
        Html = IsEmail ? content.Html : "",
        Text = IsEmail ? content.Text : content.Markdown,
        Updated = DateTimeOffset.UtcNow,
    };

    private string Add(ObservableCollection<string> list, string typed)
    {
        var leftover = new List<string>();
        foreach (var part in typed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var address = OutboxRules.Address(part);
            if (OutboxRules.IsAddress(address))
            {
                if (!list.Contains(address, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(address);
                }
            }
            else
            {
                leftover.Add(part);
            }
        }

        if (leftover.Count > 0)
        {
            Note = $"\"{string.Join(" ", leftover)}\" is not an email address.";
        }

        return string.Join(" ", leftover);
    }

    private static void Reset(ObservableCollection<string> list, IEnumerable<string> items)
    {
        list.Clear();
        foreach (var i in items)
        {
            list.Add(i);
        }
    }
}
