using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brushes = System.Windows.Media.Brushes;
using UPSGuard.Core;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Probe;

namespace UPSGuard.App;

public partial class MainWindow : Window
{
    private readonly MonitoringService _service;
    private readonly Log _log;
    private readonly Dictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resolving = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _nameGate = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _lastPollUtc;
    private DateTimeOffset? _shutdownAt;
    private DateTimeOffset _manualResultUntil;
    private DateTimeOffset _manualResultAt;
    private string _manualResult = "";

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

        // The snapshot changes only once per poll; the age of that poll and the
        // shutdown countdown still have to move every second, and a stalled
        // monitor must not keep showing a stale "Mains OK".
        _tick.Tick += (_, _) =>
        {
            UpdatePollText();
            UpdateShutdownText();
        };
        _tick.Start();
    }

    private void Render(MonitorSnapshot snapshot)
    {
        // "LAN down" / "network down" is the PC's link failing, not the mains.
        var networkProblem =
            snapshot.Detail.StartsWith("LAN down", StringComparison.Ordinal) ||
            snapshot.Detail.StartsWith("network down", StringComparison.Ordinal);
        var (text, detail, background, foreground) = snapshot.State switch
        {
            MonitorState.Online => ("Mains OK", snapshot.Detail, "#E8F5E9", "#1B5E20"),
            MonitorState.Offline => ("POWER LOST", snapshot.Detail, "#FFEBEE", "#B71C1C"),
            MonitorState.Partial => (networkProblem ? "Network problem" : "Partial outage",
                snapshot.Detail, "#FFF8E1", "#8D6E00"),
            MonitorState.Paused => ("Monitoring paused", snapshot.Detail, "#ECEFF1", "#37474F"),
            _ => ("Starting", snapshot.Detail, "#ECEFF1", "#37474F"),
        };

        // A failed poll is not an outage yet, but it must be visible: a 10-20 s
        // power blip produces one or two failures and then recovers, and the
        // banner staying plain green made that look like nothing happened.
        if (snapshot.State == MonitorState.Online && snapshot.ConsecutiveFailures > 0)
        {
            text = $"Sensor not answering ({snapshot.ConsecutiveFailures}/{_service.FailureThreshold})";
            detail = "Rechecking before calling it an outage. A short Wi-Fi drop " +
                     "does not shut the PC down.";
            background = "#FFF8E1";
            foreground = "#8D6E00";
        }

        StateText.Text = text;
        DetailText.Text = detail;
        StateBanner.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background));
        StateText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(foreground));

        PauseButton.Content = _service.MonitoringPaused ? "Resume monitoring" : "Pause monitoring";
        _lastPollUtc = snapshot.LastPollUtc;
        UpdatePollText();

        var rows = snapshot.LastGroup?.Results.Select(result => new DeviceRow
        {
            Name = snapshot.LastGroup.NameFor(result),
            Host = result.Host,
            Detail = _names.TryGetValue(result.Host, out var dns) && dns is { Length: > 0 }
                ? $"{result.Host} · {dns}"
                : result.Host,
            Status = result.Reachable ? "UP" : "DOWN",
            Colour = result.Reachable
                ? new SolidColorBrush(Color.FromRgb(0x1B, 0x5E, 0x20))
                : new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C)),
        }).ToList() ?? new List<DeviceRow>();

        DeviceList.ItemsSource = rows;

        // The DNS name comes from the router; look it up once per address and
        // re-render when it arrives.
        foreach (var host in rows.Select(row => row.Host).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_names.ContainsKey(host))
                ResolveName(host);
        }
    }

    private async void ResolveName(string host)
    {
        lock (_nameGate)
        {
            if (!_resolving.Add(host))
                return;
        }

        string? name = null;
        try
        {
            name = await LanNameResolver.ResolveAsync(host);
        }
        catch (Exception)
        {
            // A name is a nicety; the address is enough.
        }

        lock (_nameGate)
        {
            _resolving.Remove(host);
            _names[host] = name;
        }

        if (name is not null)
            _ = Dispatcher.BeginInvoke(() => Render(_service.Snapshot));
    }

    private void RenderShutdown(DateTimeOffset? at)
    {
        _shutdownAt = at;
        CancelButton.IsEnabled = at is not null;
        UpdateShutdownText();
    }

    private void UpdatePollText()
    {
        if (_service.MonitoringPaused)
        {
            PollText.Text = "Monitoring is paused - no checks are running.";
            PollText.Foreground = new SolidColorBrush(Color.FromRgb(0x8D, 0x6E, 0x00));
            return;
        }

        if (_lastPollUtc == default)
        {
            PollText.Text = "Waiting for the first check...";
            PollText.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
            return;
        }

        if (DateTimeOffset.UtcNow < _manualResultUntil)
        {
            PollText.Text = $"Manual check {_manualResultAt.ToLocalTime():HH:mm:ss} · {_manualResult}";
            PollText.Foreground = _manualResult.StartsWith("DOWN", StringComparison.Ordinal)
                ? new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C))
                : new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63));
            return;
        }

        var age = DateTimeOffset.UtcNow - _lastPollUtc;
        var interval = Math.Max(2, _service.PollIntervalSeconds);
        var text = $"Last check {_lastPollUtc.ToLocalTime():HH:mm:ss} " +
                   $"({age.TotalSeconds:0}s ago, every {interval:0}s)";

        var primary = _service.Snapshot.LastGroup?.Results.FirstOrDefault();
        if (primary is not null)
        {
            text += primary.Reachable
                ? $" · {primary.Host} answered in {primary.ElapsedMs} ms"
                : $" · {primary.Host} did not answer";
        }

        if (age.TotalSeconds > interval * 3 + 5)
        {
            text += " - monitoring looks stalled";
            PollText.Foreground = new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C));
        }
        else
        {
            PollText.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
        }
        PollText.Text = text;
    }

    private void UpdateShutdownText()
    {
        if (_shutdownAt is not { } at)
        {
            ShutdownText.Text = "";
            return;
        }

        var left = at - DateTimeOffset.Now;
        ShutdownText.Text = left <= TimeSpan.Zero
            ? "Shutting down now. Press Cancel shutdown only if you are sure."
            : $"Shutdown scheduled for {at.ToLocalTime():HH:mm:ss} " +
              $"({left.TotalMinutes:0.#} min left). Press Cancel shutdown to stay on.";
    }

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        CheckNowButton.IsEnabled = false;
        PollText.Text = "Checking the sensor now...";
        try
        {
            var result = await Task.Run(() => _service.CheckNow());
            _manualResult = result;
            _manualResultAt = DateTimeOffset.Now;
            _manualResultUntil = _manualResultAt.AddSeconds(20);
        }
        catch (Exception ex)
        {
            _manualResult = $"Check failed: {ex.Message}";
            _manualResultAt = DateTimeOffset.Now;
            _manualResultUntil = _manualResultAt.AddSeconds(20);
        }
        finally
        {
            CheckNowButton.IsEnabled = true;
            UpdatePollText();
        }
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

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            new LogWindow().Show();
        }
        catch (Exception ex)
        {
            _log.Error("Could not open the log window", ex);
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
        public string Detail { get; init; } = "";
        public string Status { get; init; } = "";
        public System.Windows.Media.Brush Colour { get; init; } = Brushes.Black;
    }
}

