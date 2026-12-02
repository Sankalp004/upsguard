using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brushes = System.Windows.Media.Brushes;
using UPSGuard.Core;
using UPSGuard.Core.Detection;

namespace UPSGuard.App;

public partial class MainWindow : Window
{
    private readonly MonitoringService _service;
    private readonly Log _log;

    public event EventHandler? HiddenToTray;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    public MainWindow(MonitoringService service, Log log)
    {
        InitializeComponent();
        _service = service;
        _log = log;
        VersionText.Text = $"v{service.Version} (C#)";

        service.SnapshotChanged += (_, snapshot) => Dispatcher.Invoke(() => Render(snapshot));
        service.ShutdownChanged += (_, at) => Dispatcher.Invoke(() => RenderShutdown(at));
        Render(service.Snapshot);
        RenderShutdown(service.ShutdownAt);
    }

    private void Render(MonitorSnapshot snapshot)
    {
        var (text, detail, background, foreground) = snapshot.State switch
        {
            MonitorState.Online => ("Mains OK", snapshot.Detail, "#E8F5E9", "#1B5E20"),
            MonitorState.Offline => ("POWER LOST", snapshot.Detail, "#FFEBEE", "#B71C1C"),
            MonitorState.Partial => ("Partial outage", snapshot.Detail, "#FFF8E1", "#8D6E00"),
            MonitorState.Paused => ("Monitoring paused", snapshot.Detail, "#ECEFF1", "#37474F"),
            _ => ("Starting", snapshot.Detail, "#ECEFF1", "#37474F"),
        };

        StateText.Text = text;
        DetailText.Text = detail;
        StateBanner.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background));
        StateText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(foreground));

        PauseButton.Content = _service.MonitoringPaused ? "Resume monitoring" : "Pause monitoring";

        var rows = snapshot.LastGroup?.Results.Select(result => new DeviceRow
        {
            Name = snapshot.LastGroup.NameFor(result),
            Host = result.Host,
            Status = result.Reachable ? "UP" : "DOWN",
            Colour = result.Reachable
                ? new SolidColorBrush(Color.FromRgb(0x1B, 0x5E, 0x20))
                : new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C)),
        }).ToList() ?? new List<DeviceRow>();

        DeviceList.ItemsSource = rows;
    }

    private void RenderShutdown(DateTimeOffset? at)
    {
        CancelButton.IsEnabled = at is not null;
        ShutdownText.Text = at is null
            ? ""
            : $"Shutdown scheduled for {at.Value.ToLocalTime():HH:mm:ss} " +
              $"({(at.Value - DateTimeOffset.Now).TotalMinutes:0.#} min left). " +
              "Press Cancel shutdown to stay on.";
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_service.MonitoringPaused)
            _service.RequestResume();
        else
            _service.RequestPause();
        Render(_service.Snapshot);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _service.RequestCancel("cancelled from the window");
        RenderShutdown(null);
    }

    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "notepad.exe",
                Arguments = $"\"{AppPaths.ConfigFile}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _log.Error("Could not open config", ex);
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e) =>
        SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void Hide_Click(object sender, RoutedEventArgs e) =>
        HiddenToTray?.Invoke(this, EventArgs.Empty);

    private void Exit_Click(object sender, RoutedEventArgs e) =>
        ExitRequested?.Invoke(this, EventArgs.Empty);

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closing the window hides it; the app lives in the tray.
        e.Cancel = true;
        HiddenToTray?.Invoke(this, EventArgs.Empty);
    }

    private sealed class DeviceRow
    {
        public string Name { get; init; } = "";
        public string Host { get; init; } = "";
        public string Status { get; init; } = "";
        public System.Windows.Media.Brush Colour { get; init; } = Brushes.Black;
    }
}

