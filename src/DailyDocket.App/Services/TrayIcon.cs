using System.Drawing;
using System.Windows;
using DailyDocket.App.ViewModels;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.LocalModel;
using DailyDocket.Core.Notifications;
using Forms = System.Windows.Forms;

namespace DailyDocket.App.Services;

/// <summary>
/// DailyDocket in the notification area: where the window goes when minimized (it keeps syncing),
/// and where notifications come from.
/// </summary>
/// <remarks>
/// Windows Forms' NotifyIcon rather than a toast library: on Windows 10 and 11 its balloon tips are
/// shown as ordinary notifications, clicking one raises an event here, and it needs no package,
/// no Start-menu shortcut and no app identity, which unpackaged toasts do.
/// </remarks>
public sealed class TrayIcon : IDisposable
{
    private readonly Window _window;
    private readonly MainViewModel _viewModel;
    private readonly OfflineDraftingViewModel _offline;
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _notifications;
    private readonly Forms.ToolStripMenuItem _localModel;
    private Notice? _shown;

    public TrayIcon(Window window, MainViewModel viewModel, OfflineDraftingViewModel offline, AppSettings settings, SettingsStore settingsStore)
    {
        _window = window;
        _viewModel = viewModel;
        _offline = offline;
        _settings = settings;
        _settingsStore = settingsStore;

        _notifications = new Forms.ToolStripMenuItem("Notifications");
        foreach (var (label, choice) in NotifyChoices)
        {
            var item = new Forms.ToolStripMenuItem(label) { Checked = settings.Notify == choice, Tag = choice };
            item.Click += (_, _) => Choose(choice);
            _notifications.DropDownItems.Add(item);
        }

        // Rebuilt each time it opens, so it always shows the current file and device.
        _localModel = new Forms.ToolStripMenuItem("Local model");
        _localModel.DropDownItems.Add("(loading)");
        _localModel.DropDownOpening += (_, _) => FillLocalModel();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open DailyDocket", null, (_, _) => ShowWindow());
        menu.Items.Add(_notifications);
        menu.Items.Add(_localModel);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => _window.Close());

        _icon = new Forms.NotifyIcon
        {
            Icon = AppIcon(),
            Text = AppInfo.ProductName,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ShowWindow();
            }
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            ShowWindow();
            if (_shown is { } notice)
            {
                _viewModel.OpenNotice(notice);
            }
        };

        _viewModel.NoticeRaised += Show;
        _offline.Ended += ShowOfflineEnded;
    }

    private static readonly (string Label, NotifyAbout Choice)[] NotifyChoices =
    [
        ("Only replies that did not send", NotifyAbout.SendProblems),
        ("Everything new that needs a reply", NotifyAbout.Everything),
        ("None", NotifyAbout.Nothing),
    ];

    private void Choose(NotifyAbout choice)
    {
        _settings.Notify = choice;
        _settingsStore.Save(_settings);
        foreach (Forms.ToolStripMenuItem item in _notifications.DropDownItems)
        {
            item.Checked = (NotifyAbout)item.Tag! == choice;
        }
    }

    /// <summary>
    /// The local model's choices: which GGUF file drafts offline or while Claude is over its limit,
    /// whether it runs on the GPU, or off. Here beside Notifications because the app has no settings
    /// window, and these are set once per computer.
    /// </summary>
    private void FillLocalModel()
    {
        var items = _localModel.DropDownItems;
        items.Clear();
        var file = _settings.LocalModelFile;
        items.Add(new Forms.ToolStripMenuItem(string.IsNullOrWhiteSpace(file) ? "Off: no model file chosen" : $"Model: {Path.GetFileName(file)}") { Enabled = false });

        // The same button as Setup's, for a computer that is already set up.
        _offline.Refresh();
        if (_offline.CanSetUp)
        {
            // The window comes up first: its status bar is where the progress, or a problem, shows.
            items.Add(_offline.ButtonLabel, null, (_, _) =>
            {
                ShowWindow();
                _offline.SetUpCommand.Execute(null);
            });
        }
        else if (_offline.IsBusy)
        {
            items.Add(new Forms.ToolStripMenuItem(_offline.Detail) { Enabled = false });
            items.Add("Pause the download", null, (_, _) => _offline.PauseOrDismissCommand.Execute(null));
        }

        items.Add("Choose model file...", null, (_, _) => ChooseModelFile());

        var onGpu = _settings.LocalModelOnGpu ?? LocalModelSetup.GpuByDefault(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        var gpu = new Forms.ToolStripMenuItem("Run on the GPU") { Checked = onGpu, Enabled = !string.IsNullOrWhiteSpace(file) };
        gpu.Click += (_, _) => SaveLocalModel(() => _settings.LocalModelOnGpu = !onGpu);
        items.Add(gpu);

        if (!string.IsNullOrWhiteSpace(file))
        {
            items.Add(new Forms.ToolStripSeparator());
            items.Add("Turn off", null, (_, _) => SaveLocalModel(() => _settings.LocalModelFile = null));
        }
    }

    private void ChooseModelFile()
    {
        var current = _settings.LocalModelFile;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the local model (a GGUF file)",
            Filter = "GGUF models (*.gguf)|*.gguf",
            InitialDirectory = string.IsNullOrWhiteSpace(current) ? "" : Path.GetDirectoryName(current) ?? "",
        };
        if (dialog.ShowDialog() == true)
        {
            SaveLocalModel(() => _settings.LocalModelFile = dialog.FileName);
        }
    }

    private void SaveLocalModel(Action change)
    {
        change();
        _settingsStore.Save(_settings);
        Serilog.Log.Information("Local model set to {File} on the {Device}", Path.GetFileName(_settings.LocalModelFile ?? "(off)"), _settings.LocalModelOnGpu switch { true => "GPU", false => "CPU", null => "default device" });
        _viewModel.LocalModelChanged();
        _offline.Refresh();
    }

    /// <summary>Brings the window back from the notification area or the taskbar.</summary>
    public void ShowWindow()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    private void Show(Notice notice)
    {
        // The last one shown is the one a click opens; Windows shows one at a time from an icon.
        _shown = notice;
        _icon.ShowBalloonTip(10_000, notice.Title, notice.Text.Length > 0 ? notice.Text : " ", Forms.ToolTipIcon.None);
    }

    /// <summary>
    /// The model's download can end an hour after it started. When the window is not there to show
    /// how, a notification does, whatever Notifications says: it answers something Mike pressed.
    /// </summary>
    private void ShowOfflineEnded(string note)
    {
        if (_window.IsVisible && _window.WindowState != WindowState.Minimized)
        {
            return;
        }

        _shown = null;
        _icon.ShowBalloonTip(10_000, "Offline drafting", note, Forms.ToolTipIcon.None);
    }

    /// <summary>The exe's own icon (once the app has one), or Windows' generic application icon.</summary>
    private static Icon AppIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && Icon.ExtractAssociatedIcon(exe) is { } icon)
            {
                return icon;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            // Fall back below.
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        _viewModel.NoticeRaised -= Show;
        _offline.Ended -= ShowOfflineEnded;

        // Hidden first: a disposed icon can otherwise linger in the notification area until hovered.
        _icon.Visible = false;
        _icon.Dispose();
    }
}
