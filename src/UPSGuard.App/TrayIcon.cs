using System.IO;
using System.Drawing;
using System.Windows.Forms;
using UPSGuard.Core;

namespace UPSGuard.App;

/// <summary>Notify-area icon: the app keeps running when the window is closed.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly MonitoringService _service;
    private readonly Log _log;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _cancelItem;

    public event EventHandler? OpenRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    public TrayIcon(MonitoringService service, Log log)
    {
        _service = service;
        _log = log;

        _pauseItem = new ToolStripMenuItem("Pause monitoring", null, (_, _) => TogglePause());
        _cancelItem = new ToolStripMenuItem("Cancel shutdown", null, (_, _) => CancelShutdown())
        {
            Enabled = false,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open UPSGuard", null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty))
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        });
        menu.Items.Add(new ToolStripMenuItem("Settings...", null, (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_cancelItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty)));

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "UPSGuard - starting",
            Visible = false,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        service.SnapshotChanged += (_, snapshot) => Update(snapshot);
        service.ShutdownChanged += (_, at) =>
        {
            _cancelItem.Enabled = at is not null;
            Update(_service.Snapshot);
        };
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
    }

    public void Show() => _icon.Visible = true;

    private void Update(Core.Detection.MonitorSnapshot snapshot)
    {
        var text = snapshot.State switch
        {
            Core.Detection.MonitorState.Online => "UPSGuard - mains OK",
            Core.Detection.MonitorState.Offline => "UPSGuard - POWER LOST",
            Core.Detection.MonitorState.Partial => "UPSGuard - partial outage",
            Core.Detection.MonitorState.Paused => "UPSGuard - paused",
            _ => "UPSGuard - starting",
        };
        // NotifyIcon.Text is limited to 63 characters.
        _icon.Text = text.Length > 63 ? text[..63] : text;
        _pauseItem.Text = _service.MonitoringPaused ? "Resume monitoring" : "Pause monitoring";
    }

    private void TogglePause()
    {
        if (_service.MonitoringPaused)
            _service.RequestResume();
        else
            _service.RequestPause();
        Update(_service.Snapshot);
    }

    private void CancelShutdown()
    {
        _service.RequestCancel("cancelled from the tray menu");
        Update(_service.Snapshot);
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
