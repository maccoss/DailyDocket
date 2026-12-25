using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DailyDocket.App.Services;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.LocalModel;
using Microsoft.Extensions.Logging;

namespace DailyDocket.App.ViewModels;

/// <summary>
/// Set up offline drafting: one press downloads the recommended model and turns it on. Shared by
/// Setup, the tray menu and the status bar, since the download runs for a long time and must
/// outlive the Setup window that started it.
/// </summary>
public sealed partial class OfflineDraftingViewModel : ObservableObject, IDisposable
{
    private readonly ModelFile _model;
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;
    private readonly ModelDownloader _downloader;
    private readonly string _folder;
    private readonly Func<long> _memoryBytes;
    private readonly Func<long> _graphicsBytes;
    private readonly ILogger<OfflineDraftingViewModel> _log;
    private CancellationTokenSource? _download;

    /// <summary>Why the last try failed, until it is dismissed, tried again or a model is chosen.</summary>
    private string? _failure;

    public OfflineDraftingViewModel(AppSettings settings, SettingsStore settingsStore, ModelDownloader downloader, AppPaths paths, ILogger<OfflineDraftingViewModel> log)
        : this(settings, settingsStore, downloader, paths, log, ModelFile.Recommended, () => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, GraphicsMemory.DedicatedBytes)
    {
    }

    /// <summary>For the tests: a small file, on a computer of any size.</summary>
    internal OfflineDraftingViewModel(AppSettings settings, SettingsStore settingsStore, ModelDownloader downloader, AppPaths paths, ILogger<OfflineDraftingViewModel> log,
        ModelFile model, Func<long> memoryBytes, Func<long> graphicsBytes)
    {
        _model = model;
        _settings = settings;
        _settingsStore = settingsStore;
        _downloader = downloader;
        _folder = paths.ModelDirectory;
        _memoryBytes = memoryBytes;
        _graphicsBytes = graphicsBytes;
        _log = log;
        Refresh();
    }

    /// <summary>Raised when a finished download turned the local model on.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised with the note when set-up ends, well or badly (not when paused): the window that shows
    /// the note may be hidden by then, so the tray icon says it too.
    /// </summary>
    public event Action<string>? Ended;

    /// <summary>What the status bar shows: the progress, or how the download ended; empty otherwise.</summary>
    [ObservableProperty]
    public partial string Note { get; set; } = "";

    /// <summary>The status bar's button: Pause while downloading, OK to clear how it ended.</summary>
    [ObservableProperty]
    public partial string NoteButton { get; set; } = "";

    /// <summary>The line under the heading in Setup.</summary>
    [ObservableProperty]
    public partial string Detail { get; set; } = "";

    [ObservableProperty]
    public partial string ButtonLabel { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetUp))]
    public partial bool IsBusy { get; set; }

    /// <summary>Whether a usable model file is chosen, this one or another.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetUp))]
    public partial bool HasModel { get; set; }

    public bool CanSetUp => !IsBusy && !HasModel;

    /// <summary>Reads the settings and the disk again: when Setup or the tray menu opens, or changed something.</summary>
    public void Refresh()
    {
        HasModel = !string.IsNullOrWhiteSpace(_settings.LocalModelFile) && File.Exists(_settings.LocalModelFile);
        if (IsBusy)
        {
            return;
        }

        var part = new FileInfo(ModelDownloader.PartPath(_model, _folder));
        var target = new FileInfo(ModelDownloader.TargetPath(_model, _folder));
        if (HasModel)
        {
            _failure = null;
            Detail = $"On, with {Path.GetFileName(_settings.LocalModelFile)}. It drafts replies when you are offline or Claude is over its limit.";
            ButtonLabel = "";
        }
        else if (target.Exists && target.Length == _model.Bytes)
        {
            Detail = $"Off. {_model.Name} is already on this computer.";
            ButtonLabel = "Turn on offline drafting";
        }
        else if (part.Exists)
        {
            Detail = $"{ModelDownloader.Gigabytes(part.Length)} of {ModelDownloader.Gigabytes(_model.Bytes)} of {_model.Name} has arrived.";
            ButtonLabel = "Resume the download";
        }
        else if (target.Exists)
        {
            Detail = $"This computer has another version of {_model.Name}. Setting up downloads the tested one ({ModelDownloader.Gigabytes(_model.Bytes)}) and replaces it; to use the one here, choose it from the tray icon's Local model menu.";
            ButtonLabel = "Set up offline drafting";
        }
        else
        {
            Detail = $"Optional: {_model.Name} drafts replies on this computer when you are offline or Claude is over its limit. It downloads once ({ModelDownloader.Gigabytes(_model.Bytes)}), and you can keep working meanwhile.";
            ButtonLabel = "Set up offline drafting";
        }

        Detail = _failure ?? Detail;
    }

    [RelayCommand]
    private async Task SetUpAsync()
    {
        _failure = null;
        Refresh();
        if (!CanSetUp)
        {
            return;
        }

        if (LocalModelSetup.ProblemBeforeDownload(_settings, _memoryBytes()) is { } problem)
        {
            Fail(problem);
            return;
        }

        IsBusy = true;
        using var download = new CancellationTokenSource();
        _download = download;
        Show(new ModelProgress(ModelStage.Downloading, 0, _model.Bytes));
        string? ready = null;
        try
        {
            // Progress<T> reports on the thread that made it, the UI thread here.
            var progress = new Progress<ModelProgress>(p => { if (IsBusy) { Show(p); } });
            var path = await _downloader.DownloadAsync(_model, _folder, progress, download.Token);

            // Another file may have been chosen from the tray menu during the download: that wins.
            if (string.IsNullOrWhiteSpace(_settings.LocalModelFile) || !File.Exists(_settings.LocalModelFile))
            {
                _settings.LocalModelFile = path;

                // One press must also pick the device; a choice already made in the tray menu stands.
                _settings.LocalModelOnGpu ??= LocalModelSetup.GpuFits(_model.Bytes, _graphicsBytes(), RuntimeInformation.ProcessArchitecture);
                _settingsStore.Save(_settings);
                _log.LogInformation("Offline drafting set up with {File} on the {Device}", _model.FileName, _settings.LocalModelOnGpu == true ? "GPU" : "CPU");
            }

            ready = "Offline drafting is ready.";
            Changed?.Invoke();
        }
        catch (OperationCanceledException)
        {
            // Paused: Setup and the tray menu offer to resume.
        }
        catch (InvalidOperationException e)
        {
            _log.LogWarning(e, "Setting up offline drafting failed");
            _failure = e.Message;
        }
        catch (Exception e)
        {
            // Anything else too: escaping, it would leave the status bar saying "Downloading" for good.
            _log.LogError(e, "Setting up offline drafting failed unexpectedly");
            _failure = $"Offline drafting could not be set up ({e.Message}). Try again; the log says more.";
        }
        finally
        {
            _download = null;
            IsBusy = false;
        }

        if (_failure is { } failure)
        {
            Fail(failure);
        }
        else
        {
            End(ready ?? "");
        }
    }

    /// <summary>Pauses the download, keeping what has arrived, or clears the note about how it ended.</summary>
    [RelayCommand]
    private void PauseOrDismiss()
    {
        if (_download is { } download)
        {
            download.Cancel();
        }
        else
        {
            Note = "";
            _failure = null;
            Refresh();
        }
    }

    private void Show(ModelProgress progress)
    {
        Note = Detail = Describe(progress);
        NoteButton = "Pause";
    }

    /// <summary>Shows a failure in Setup as well, which may be covering the status bar.</summary>
    private void Fail(string problem)
    {
        _failure = problem;
        End(problem);
    }

    private void End(string note)
    {
        Refresh();
        Note = note;
        NoteButton = "OK";
        if (note.Length > 0)
        {
            Ended?.Invoke(note);
        }
    }

    public static string Describe(ModelProgress progress)
    {
        var amount = $"{ModelDownloader.Gigabytes(progress.Done)} of {ModelDownloader.Gigabytes(progress.Total)}";
        return progress.Stage switch
        {
            ModelStage.Checking => "Checking the offline model...",
            ModelStage.Waiting => $"Waiting for the connection to download the offline model ({amount})",
            _ => $"{(progress.Replaces ? "Replacing the offline model, whose file has changed" : "Downloading the offline model")}: {amount} ({100 * progress.Done / Math.Max(1, progress.Total)}%)",
        };
    }

    // Closing the app pauses the download; the part stays for next time.
    public void Dispose() => _download?.Cancel();
}
