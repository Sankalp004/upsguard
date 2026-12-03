using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using UPSGuard.Core;
using UPSGuard.Core.Boot;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Quiet;
using UPSGuard.Core.Updates;

namespace UPSGuard.App;

/// <summary>
/// Notify-area icon and menu. Mirrors the Python build's tray: live status,
/// watch/timer/overlay toggles, DND, shutdown delay, check/test, settings,
/// logs, config and autostart. The elevated boot/watchdog tasks are managed by
/// the installer and Settings, so they are intentionally not duplicated here.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly MonitoringService _service;
    private readonly Log _log;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _watchItem;
    private readonly ToolStripMenuItem _timerItem;
    private readonly ToolStripMenuItem _overlayItem;
    private ToolStripMenuItem _dndScheduleItem = null!;
    private readonly ToolStripMenuItem _cancelItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly List<(ToolStripMenuItem Item, int Minutes)> _delayItems = new();

    public event EventHandler? OpenRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? LiveLogRequested;
    public event EventHandler? ExitRequested;

    public TrayIcon(MonitoringService service, Log log)
    {
        _service = service;
        _log = log;

        _statusItem = new ToolStripMenuItem("Starting")
        {
            Enabled = false,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
        };
        _watchItem = Check("Watch for power loss", ToggleWatch);
        _timerItem = Check("Auto-shutdown timer", ToggleTimer);
        _overlayItem = Check("Full-screen alert", ToggleOverlay);
        _cancelItem = Item("Cancel pending shutdown", CancelShutdown);
        _autostartItem = Check("Start with Windows", ToggleAutostart);
        _updateItem = Item("Check for updates", CheckForUpdates);
        _cancelItem.Enabled = false;

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_watchItem);
        menu.Items.Add(_timerItem);
        menu.Items.Add(_overlayItem);
        menu.Items.Add(BuildDndMenu());
        menu.Items.Add(BuildDelayMenu());
        menu.Items.Add(_cancelItem);
        menu.Items.Add(Item("Check sensors now", CheckPlugNow));
        menu.Items.Add(Item("Send test message to phone", SendTestMessage));
        menu.Items.Add(_updateItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Open UPSGuard", null,
            (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty)) { Font = new Font("Segoe UI", 9F, FontStyle.Bold) });
        menu.Items.Add(new ToolStripMenuItem("Settings...", null,
            (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(new ToolStripMenuItem("Live log", null,
            (_, _) => LiveLogRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(Item("Open log folder", () => OpenPath(AppPaths.LogDir)));
        menu.Items.Add(Item("Open config file", () => OpenTextFile(AppPaths.ConfigFile)));
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null,
            (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty)));

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "UPSGuard - starting",
            Visible = false,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        service.SnapshotChanged += (_, snapshot) => Update(snapshot);
        service.ShutdownChanged += (_, _) => Update(service.Snapshot);
        service.AlertRaised += (_, message) =>
        {
            try
            {
                _icon.ShowBalloonTip(10_000, "UPSGuard", message, ToolTipIcon.Warning);
            }
            catch (Exception ex)
            {
                _log.Error("Tray balloon failed", ex);
            }
        };
        service.UpdateChecked += (_, result) => OnUi(() =>
        {
            RefreshMenu();
            if (result.IsUpdateAvailable)
                Balloon($"v{result.LatestVersion} is available - open the menu to get it.", "UPSGuard update");
        });

        RefreshMenu();
    }

    public void Show()
    {
        _icon.Visible = true;
        RefreshMenu();
    }

    // -- menu construction --------------------------------------------------- #

    private static ToolStripMenuItem Item(string text, Action action)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    private static ToolStripMenuItem Check(string text, Action action)
    {
        var item = new ToolStripMenuItem(text) { CheckOnClick = false };
        item.Click += (_, _) => action();
        return item;
    }

    private ToolStripMenuItem BuildDndMenu()
    {
        var dnd = new ToolStripMenuItem("Alarm DND (this PC)");
        _dndScheduleItem = Check("Quiet hours schedule", ToggleDndSchedule);
        dnd.DropDownItems.Add(_dndScheduleItem);
        dnd.DropDownItems.Add(new ToolStripSeparator());
        dnd.DropDownItems.Add(Item("Silence for 30 min", () => Mute(30)));
        dnd.DropDownItems.Add(Item("Silence for 1 hour", () => Mute(60)));
        dnd.DropDownItems.Add(Item("Silence for 4 hours", () => Mute(240)));
        dnd.DropDownItems.Add(Item("Silence until I turn it back on", () => Mute(0)));
        dnd.DropDownItems.Add(Item("Silence completely (no toast)",
            () => Mute(0, QuietHours.ModeAll)));
        dnd.DropDownItems.Add(new ToolStripSeparator());
        dnd.DropDownItems.Add(Item("Alarm back on", Unmute));
        return dnd;
    }

    private ToolStripMenuItem BuildDelayMenu()
    {
        var delay = new ToolStripMenuItem("Shutdown after");
        foreach (var minutes in new[] { 2, 5, 10, 15, 30, 60 })
        {
            var value = minutes;
            var item = Item($"{value} min", () => SetDelay(value));
            _delayItems.Add((item, value));
            delay.DropDownItems.Add(item);
        }
        return delay;
    }

    // -- state --------------------------------------------------------------- #

    private void Update(MonitorSnapshot snapshot)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => Update(snapshot)));
            return;
        }

        var text = snapshot.State switch
        {
            MonitorState.Online => "UPSGuard - mains OK",
            MonitorState.Offline => "UPSGuard - POWER LOST",
            MonitorState.Partial => "UPSGuard - partial outage",
            MonitorState.Paused => "UPSGuard - paused",
            _ => "UPSGuard - starting",
        };
        // NotifyIcon.Text is limited to 63 characters.
        _icon.Text = text.Length > 63 ? text[..63] : text;
        RefreshMenu();
    }

    private void RefreshMenu()
    {
        var snapshot = _service.Snapshot;
        _statusItem.Text = snapshot.State switch
        {
            MonitorState.Online => "Mains OK - " + snapshot.Detail,
            MonitorState.Offline => "POWER LOST - " + snapshot.Detail,
            MonitorState.Partial => "Partial outage - " + snapshot.Detail,
            MonitorState.Paused => "Monitoring paused",
            _ => "Starting",
        };
        _watchItem.Checked = !_service.MonitoringPaused;
        _timerItem.Checked = _service.TimerEnabled;
        _overlayItem.Checked = _service.OverlayEnabled;
        _dndScheduleItem.Checked = _service.Dnd.Enabled;
        _cancelItem.Enabled = _service.ShutdownAt is not null;
        try
        {
            _autostartItem.Checked = Autostart.IsEnabled();
        }
        catch (Exception)
        {
            _autostartItem.Checked = false;
        }
        foreach (var (item, minutes) in _delayItems)
            item.Checked = Math.Abs(_service.ShutdownDelaySeconds - minutes * 60) < 1;

        var update = _service.Updates;
        _updateItem.Text = update.IsUpdateAvailable
            ? $"Update available: v{update.LatestVersion}"
            : update.State == UpdateState.Failed
                ? "Check for updates (last check failed)"
                : "Check for updates";
    }

    // -- actions ------------------------------------------------------------- #

    private void ToggleWatch()
    {
        if (_service.MonitoringPaused)
        {
            _service.RequestResume();
            Balloon("Watching the plug again.", "UPSGuard enabled");
        }
        else
        {
            _service.RequestPause();
            Balloon("Monitoring stopped. No automatic shutdown will happen.",
                "UPSGuard disabled");
        }
        RefreshMenu();
    }

    private void ToggleTimer()
    {
        var enabled = !_service.TimerEnabled;
        _service.SetTimer(enabled);
        Balloon(enabled
            ? "Outages will now power the PC down."
            : "Timer off: outages will only alert. The PC stays on.",
            "Auto-shutdown timer");
        RefreshMenu();
    }

    private void ToggleOverlay()
    {
        var enabled = !_service.OverlayEnabled;
        _service.SetOverlay(enabled);
        Balloon(enabled
            ? "Full-screen warning is on again."
            : "Screen alerts off. Telegram alerts keep working.",
            "Full-screen alert");
        RefreshMenu();
    }

    private void ToggleDndSchedule()
    {
        Balloon(_service.SetDndSchedule(!_service.Dnd.Enabled), "Alarm DND");
        RefreshMenu();
    }

    private void Mute(double minutes, string mode = QuietHours.ModeSilent)
    {
        Balloon(_service.MuteAlarm(minutes, mode), "Alarm DND");
        RefreshMenu();
    }

    private void Unmute()
    {
        Balloon(_service.UnmuteAlarm(), "Alarm DND");
        RefreshMenu();
    }

    private void SetDelay(int minutes)
    {
        _service.SetDelay(minutes * 60);
        Balloon($"After an outage the PC waits {minutes} min before shutting down.",
            "Shutdown delay");
        RefreshMenu();
    }

    private void CancelShutdown()
    {
        _service.RequestCancel("cancelled from the tray menu");
        Balloon("The pending shutdown was cancelled.", "UPSGuard");
        RefreshMenu();
    }

    private void CheckPlugNow()
    {
        Balloon("Checking the plugs ...", "UPSGuard");
        _ = Task.Run(() =>
        {
            var result = _service.CheckNow();
            OnUi(() => Balloon(result, "Plug check"));
        });
    }

    private void SendTestMessage()
    {
        Balloon("Sending a test message ...", "UPSGuard");
        _ = Task.Run(async () =>
        {
            var sent = await _service.SendTestNotificationAsync().ConfigureAwait(false);
            OnUi(() => Balloon(sent
                ? "Test message delivered."
                : "No remote channel accepted the test message - check the log.",
                "UPSGuard"));
        });
    }

    private void CheckForUpdates()
    {
        var known = _service.Updates;
        if (known.IsUpdateAvailable)
        {
            OpenRelease(known.Release?.Url);
            return;
        }

        Balloon("Checking GitHub for a newer version ...", "UPSGuard");
        _ = Task.Run(async () =>
        {
            var result = await _service.CheckForUpdatesAsync().ConfigureAwait(false);
            OnUi(() =>
            {
                if (!result.IsUpdateAvailable)
                {
                    Balloon(result.StatusLine, "UPSGuard update");
                    return;
                }
                var open = MessageBox.Show(
                    $"UPSGuard v{result.LatestVersion} is available (you have v{result.CurrentVersion}).\n\n" +
                    "Open the release page to download the installer? Your settings stay.",
                    "UPSGuard update", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (open == DialogResult.Yes)
                    OpenRelease(result.Release?.Url);
            });
        });
    }

    private void OpenRelease(string? url) =>
        OpenUrl(string.IsNullOrWhiteSpace(url) ? UpdateChecker.ReleasesUrl : url);

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error($"Could not open {url}", ex);
            Balloon($"Could not open the browser: {ex.Message}", "UPSGuard");
        }
    }

    private void ToggleAutostart()
    {
        var enabled = !Autostart.IsEnabled();
        try
        {
            Autostart.SetEnabled(enabled);
            Balloon(enabled
                ? "UPSGuard will start when you sign in."
                : "UPSGuard will no longer start automatically.",
                "Start with Windows");
        }
        catch (Exception ex)
        {
            _log.Error("Could not change autostart", ex);
            Balloon($"Could not change autostart: {ex.Message}", "UPSGuard");
        }
        RefreshMenu();
    }

    private void OpenPath(string target)
    {
        try
        {
            if (Directory.Exists(target))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"")
                {
                    UseShellExecute = true,
                });
            else
                OpenTextFile(target);
        }
        catch (Exception ex)
        {
            _log.Error($"Could not open {target}", ex);
        }
    }

    private void OpenTextFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                Balloon($"{path} does not exist yet.", "Not found");
                return;
            }
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _log.Error($"Could not open {path}", ex);
        }
    }

    private void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    private void Balloon(string message, string title)
    {
        try
        {
            _icon.ShowBalloonTip(6000, title, message, ToolTipIcon.Info);
        }
        catch (Exception)
        {
            // The tray icon may already be gone during shutdown.
        }
    }

    private static Icon LoadIcon()
    {
        var path = Path.Combine(AppPaths.InstallDir, "assets", "upsguard.ico");
        if (File.Exists(path))
        {
            try
            {
                return new Icon(path);
            }
            catch (ArgumentException)
            {
            }
        }
        return SystemIcons.Shield;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
