using System.IO;
using System.Security.Principal;
using UPSGuard.Core;
using UPSGuard.Core.Audio;
using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Exec;
using UPSGuard.Core.History;
using UPSGuard.Core.Lifecycle;
using UPSGuard.Core.Notify;
using UPSGuard.Core.Power;
using UPSGuard.Core.Probe;
using UPSGuard.Core.Quiet;
using UPSGuard.Core.Sessions;
using UPSGuard.Core.Telegram;
using UPSGuard.Core.Updates;

namespace UPSGuard.App;

public sealed record TestAlertRequest(int Seconds, string Title, string Message);

/// <summary>
/// Wires the pieces together: probe loop, shutdown countdown, every alert
/// channel, the Telegram command loop, DND and the tray notifications.
/// </summary>
public sealed class MonitoringService : IBotHost, IDisposable
{
    private readonly Log _log;
    private readonly UPSGuard.Core.Detection.Monitor _monitor;
    private readonly PowerScheduler _scheduler;
    private readonly AudioSwitcher _audio = new();
    private readonly SessionManager _sessions = new();
    private readonly OutageHistory _history = new();
    private readonly UpdateChecker _update = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _configGate = new();
    private readonly object _stopGate = new();
    private readonly object _updateGate = new();
    private TelegramClient? _telegramClient;
    private TelegramBot? _bot;
    private Dispatcher? _dispatcher;
    private Task? _monitorTask;
    private Task? _botTask;
    private SessionEndWatcher? _sessionWatcher;
    private System.Threading.Timer? _reloadTimer;
    private System.Threading.Timer? _heartbeatTimer;
    private System.Threading.Timer? _updateTimer;
    private System.Threading.Timer? _spoolTimer;
    private int _spoolFlushing;
    private UpdateResult _updateResult;
    private bool _updateRunning;
    private DateTime _configStamp;
    private AppConfig _config;
    private ExitMarker? _previousExit;
    private DateTimeOffset _startedAt = DateTimeOffset.Now;
    private DateTimeOffset _snoozeUntil = DateTimeOffset.MinValue;
    private string? _exitReason;
    private bool _farewellSent;
    private bool _started;
    private bool _stopped;
    private bool _takeoverFromBoot;

    public MonitoringService(AppConfig config, Log log, IProbeClient? probe = null,
        bool takeoverFromBoot = false)
    {
        _config = config;
        _configStamp = File.Exists(AppPaths.ConfigFile)
            ? File.GetLastWriteTimeUtc(AppPaths.ConfigFile)
            : DateTime.MinValue;
        _log = log;
        _monitor = new UPSGuard.Core.Detection.Monitor(config, log, probe);
        _scheduler = new PowerScheduler(config.Shutdown, log) { DryRun = config.DryRun };
        _updateResult = UpdateChecker.ReadCache(AppPaths.UpdateCacheFile) ?? new UpdateResult();
        _takeoverFromBoot = takeoverFromBoot;

        _monitor.SnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.State == UPSGuard.Core.Detection.MonitorState.Paused)
            {
                _scheduler.Cancel("monitoring paused");
                AlertWindow.HideOverlay();
            }
            SnapshotChanged?.Invoke(this, snapshot);
            WriteState(snapshot);
        };
        _monitor.OutageDetected += OnOutage;
        _monitor.PowerRestored += OnRestore;
        _monitor.PartialAlert += OnPartialAlert;
        _monitor.CancelRequested += (_, _) =>
        {
            _scheduler.Cancel("cancel.request file");
            AlertWindow.HideOverlay();
        };
        _scheduler.ShutdownScheduled += (_, at) =>
        {
            ShutdownChanged?.Invoke(this, at);
            if (at is not null)
                WriteState();
        };
        _scheduler.PowerActionStarting += OnPowerActionStarting;
    }

    public event EventHandler<MonitorSnapshot>? SnapshotChanged;
    public event EventHandler<DateTimeOffset?>? ShutdownChanged;
    public event EventHandler<string>? AlertRaised;
    public event EventHandler<TestAlertRequest>? TestAlertRequested;
    public event EventHandler<UpdateResult>? UpdateChecked;

    // -- IBotHost ------------------------------------------------------------ #

    public MonitorSnapshot Snapshot => _monitor.Snapshot;
    public string Version => AppPaths.AppVersion;
    public string HostName => Environment.MachineName;
    public bool MonitoringPaused => File.Exists(AppPaths.PausedFile);
    public DateTimeOffset? ShutdownAt => _scheduler.ShutdownAt;
    public DateTimeOffset? StartedAt => _startedAt;
    public double ShutdownDelaySeconds => _config.Shutdown.DelaySeconds;
    public double PollIntervalSeconds => _config.Detection.PollIntervalSeconds;
    public int FailureThreshold => Math.Max(1, _config.Detection.FailureThreshold);
    public DndConfig Dnd => _config.Notify.Dnd;
    public TelegramConfig Telegram => _config.Notify.Channels.Telegram;
    public string LastExitText => ExitMarkerStore.DescribePrevious(_previousExit);
    public int PendingAlerts => _dispatcher?.PendingSpoolCount() ?? 0;
    public HistorySummary History => _history.Summary();
    public UpdateResult Updates
    {
        get
        {
            lock (_updateGate)
                return _updateResult;
        }
    }
    public bool UpdateCheckRunning
    {
        get
        {
            lock (_updateGate)
                return _updateRunning;
        }
    }
    public bool TimerEnabled => !File.Exists(AppPaths.TimerOffFile);
    public bool OverlayEnabled => _config.Notify.DesktopOverlay;
    public bool DryRun => _config.DryRun;
    public bool ReadOnlyExec => _config.Notify.ReadOnly;
    public bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public string MonitorState =>
        ShutdownAt is not null ? "countdown" : MonitoringPaused ? "paused" : "monitoring";

    // -- lifecycle ----------------------------------------------------------- #

    public void Start()
    {
        if (_started)
            return;
        _started = true;

        AppPaths.EnsureDirs();
        File.Delete(AppPaths.ExitFile);

        // Capture how the previous run ended before this run overwrites the marker.
        _previousExit = ExitMarkerStore.Read();
        _startedAt = DateTimeOffset.Now;
        // On a takeover the boot monitor is the same monitor that just exited
        // cleanly. Monitoring has been continuous since boot, so keep its
        // "running since" time rather than resetting it to the sign-in moment.
        if (_takeoverFromBoot && _previousExit?.Started is { } bootStart)
        {
            _startedAt = bootStart;
            ExitMarkerStore.Write(false, "running", newRun: false);
        }
        else
        {
            ExitMarkerStore.Write(false, "running", newRun: true);
        }
        _history.Record(HistoryKind.Started, $"UPSGuard {Version} started");
        WriteState();

        _monitorTask = Task.Run(() => _monitor.RunAsync(_cts.Token));

        var telegram = _config.Notify.Channels.Telegram;
        if (telegram.IsConfigured)
        {
            _telegramClient = new TelegramClient(telegram.BotToken);
            _bot = new TelegramBot(_telegramClient, telegram, this, _log);
            _botTask = Task.Run(() => _bot.RunAsync(_cts.Token));
        }
        else
        {
            _log.Info("Telegram is not configured - commands are off");
        }

        BuildDispatcher();

        if (_config.Notify.AnnounceSessionEnd)
        {
            _sessionWatcher = new SessionEndWatcher(OnSessionEnd, OnSessionEndCancelled);
            if (_sessionWatcher.Start())
                _log.Info("Watching for Windows-initiated shutdowns");
        }

        if (_dispatcher is { HasChannels: true })
            _ = FlushSpoolAsync();

        // One announcement per boot. Windows can start the boot monitor again
        // in the same boot (task re-run, second update reboot, watchdog); the
        // tray then takes over. None of that should send a second "is running".
        if (_config.Notify.AnnounceStartup && !_takeoverFromBoot &&
            StartupAnnouncer.AnnounceThisBoot())
            _ = AnnounceStartupAsync();

        _reloadTimer = new System.Threading.Timer(_ => CheckConfigReload(), null,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        _heartbeatTimer = new System.Threading.Timer(_ => ExitMarkerStore.TouchRunning(), null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        _updateTimer = new System.Threading.Timer(_ => MaybeCheckForUpdates(), null,
            TimeSpan.FromSeconds(30), TimeSpan.FromHours(6));
        // Startup can be before the network is back (the outage that caused the
        // reboot). Keep retrying the outbox instead of hoping the first attempt
        // at boot succeeded.
        _spoolTimer = new System.Threading.Timer(_ => RetrySpooledAlerts(), null,
            TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(45));
    }

    private void RetrySpooledAlerts()
    {
        var dispatcher = _dispatcher;
        if (_stopped || dispatcher is null || !dispatcher.HasChannels)
            return;
        if (dispatcher.PendingSpoolCount() == 0)
            return;
        if (Interlocked.CompareExchange(ref _spoolFlushing, 1, 0) != 0)
            return;
        _ = FlushSpoolAsync().ContinueWith(
            _ => Interlocked.Exchange(ref _spoolFlushing, 0),
            TaskScheduler.Default);
    }

    private void BuildDispatcher()
    {
        _dispatcher = new Dispatcher(_config.Notify, _telegramClient, _log);
    }

    /// <summary>Pick up config.json edits without a restart (Telegram credentials need one).</summary>
    private void CheckConfigReload()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(AppPaths.ConfigFile);
            if (stamp == _configStamp)
                return;
            _configStamp = stamp;

            var fresh = ConfigStore.Load();
            if (fresh.Notify.Channels.Telegram.BotToken != _config.Notify.Channels.Telegram.BotToken ||
                fresh.Notify.Channels.Telegram.ChatId != _config.Notify.Channels.Telegram.ChatId ||
                fresh.Notify.Channels.Telegram.Enabled != _config.Notify.Channels.Telegram.Enabled)
            {
                _log.Warn("Telegram settings changed - restart UPSGuard to apply them");
            }
            ApplyConfig(fresh);
            _log.Info("config.json reloaded");
        }
        catch (Exception ex)
        {
            _log.Error("Could not reload config.json", ex);
        }
    }

    public void Stop()
    {
        lock (_stopGate)
        {
            if (_stopped)
                return;
            _stopped = true;
        }

        File.WriteAllText(AppPaths.ExitFile, DateTime.Now.ToString("O"));
        _history.Record(HistoryKind.Stopped, _exitReason ?? "app exit");
        ExitMarkerStore.Write(true, _exitReason ?? "app exit");
        _cts.Cancel();
        _scheduler.Cancel("app exiting");
        _sessionWatcher?.Stop();
        WriteState();
        try
        {
            Task.WaitAll(new[] { _monitorTask, _botTask }.Where(t => t is not null).ToArray()!,
                TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }

    /// <summary>Persist the same runtime/state.json shape the Python build used.</summary>
    private void WriteState(MonitorSnapshot? snapshot = null)
    {
        snapshot ??= _monitor.Snapshot;
        var state = ShutdownAt is not null ? "countdown"
            : MonitoringPaused ? "paused"
            : snapshot.State == UPSGuard.Core.Detection.MonitorState.Offline ? "alert"
            : "monitoring";
        StateStore.Write(state, snapshot.ConsecutiveFailures, ShutdownAt, _startedAt, HostName);
    }

    public void ApplyConfig(AppConfig config)
    {
        lock (_configGate)
        {
            _config = config;
            _monitor.UpdateConfig(config);
            _scheduler.UpdateConfig(config.Shutdown);
            _scheduler.DryRun = config.DryRun;
        }
        if (!config.Notify.DesktopOverlay)
            AlertWindow.HideOverlay();
        if (_started)
        {
            BuildDispatcher();
            WriteState();
        }
    }

    public void SaveConfig()
    {
        try
        {
            lock (_configGate)
                ConfigStore.Save(_config);
        }
        catch (Exception ex)
        {
            _log.Error("Could not save config.json", ex);
        }
    }

    // -- update check -------------------------------------------------------- #

    private void MaybeCheckForUpdates()
    {
        lock (_updateGate)
        {
            if (_updateRunning)
                return;
            if ((_updateResult.State is UpdateState.UpToDate or UpdateState.Available) &&
                _updateResult.CurrentVersion == Version &&
                DateTimeOffset.Now - _updateResult.CheckedAt < TimeSpan.FromHours(24))
                return;
        }
        _ = CheckForUpdatesAsync();
    }

    /// <summary>
    /// Ask GitHub for the latest release. The app never downloads or installs
    /// anything by itself - the caller only offers the release page.
    /// </summary>
    public async Task<UpdateResult> CheckForUpdatesAsync()
    {
        lock (_updateGate)
        {
            if (_updateRunning)
                return _updateResult;
            _updateRunning = true;
            _updateResult = _updateResult with { State = UpdateState.Checking };
        }
        RaiseUpdateChecked();

        try
        {
            var result = await _update.CheckAsync(Version, _cts.Token).ConfigureAwait(false);
            UpdateChecker.WriteCache(AppPaths.UpdateCacheFile, result);
            lock (_updateGate)
                _updateResult = result;
            _log.Info($"Update check: {result.StatusLine}");
            return result;
        }
        catch (OperationCanceledException)
        {
            return Updates;
        }
        finally
        {
            lock (_updateGate)
                _updateRunning = false;
            RaiseUpdateChecked();
        }
    }

    public void RequestUpdateCheck() => _ = CheckForUpdatesAsync();

    private void RaiseUpdateChecked()
    {
        var result = Updates;
        try
        {
            UpdateChecked?.Invoke(this, result);
        }
        catch (Exception ex)
        {
            _log.Warn($"Update listener failed: {ex.Message}");
        }
    }

    // -- policy changes ------------------------------------------------------ #

    public void RequestCancel(string reason)
    {
        var hadCountdown = _scheduler.ShutdownAt is not null;
        _scheduler.Cancel(reason);
        AlertWindow.HideOverlay();
        if (hadCountdown)
            _history.Record(HistoryKind.Cancelled, reason);
        WriteState();
    }

    public void RequestPause()
    {
        AppPaths.EnsureDirs();
        File.WriteAllText(AppPaths.PausedFile, DateTime.Now.ToString("O"));
        _scheduler.Cancel("monitoring paused");
        AlertWindow.HideOverlay();
        WriteState();
        _log.Warn("Monitoring paused by the user");
    }

    public void RequestResume()
    {
        if (File.Exists(AppPaths.PausedFile))
            File.Delete(AppPaths.PausedFile);
        WriteState();
        _log.Info("Monitoring resumed");
    }

    public void SetTimer(bool enabled)
    {
        AppPaths.EnsureDirs();
        if (enabled)
        {
            if (File.Exists(AppPaths.TimerOffFile))
                File.Delete(AppPaths.TimerOffFile);
        }
        else
        {
            File.WriteAllText(AppPaths.TimerOffFile, DateTime.Now.ToString("O"));
            _scheduler.Cancel("timer turned off");
            AlertWindow.HideOverlay();
        }
        WriteState();
        _log.Warn($"Auto-shutdown timer {(enabled ? "on" : "off")}");
    }

    public void SetDelay(double seconds)
    {
        seconds = Math.Max(0, seconds);
        lock (_configGate)
        {
            _config.Shutdown.DelaySeconds = seconds;
            _scheduler.UpdateConfig(_config.Shutdown);
        }
        SaveConfig();
        WriteState();
        _log.Info($"Shutdown delay set to {seconds:0}s");
    }

    public void SetOverlay(bool enabled)
    {
        lock (_configGate)
            _config.Notify.DesktopOverlay = enabled;
        if (!enabled)
            AlertWindow.HideOverlay();
        SaveConfig();
        _log.Warn($"Full-screen alert {(enabled ? "on" : "off")}");
    }

    public void SetReadOnly(bool enabled)
    {
        lock (_configGate)
            _config.Notify.ReadOnly = enabled;
        SaveConfig();
        _log.Warn($"Telegram read-only mode {(enabled ? "enabled" : "disabled")}");
    }

    // -- plugs --------------------------------------------------------------- #

    public IReadOnlyList<PlugEntry> PlugEntries()
    {
        var plug = _config.Plug;
        var rows = new List<PlugEntry>();
        foreach (var host in plug.AllHosts())
        {
            var mac = plug.Macs.GetValueOrDefault(host) ?? "";
            if (mac.Length == 0 &&
                string.Equals(host, plug.Host, StringComparison.OrdinalIgnoreCase))
                mac = plug.Mac ?? "";
            var label = plug.Labels.GetValueOrDefault(host)
                        ?? (mac.Length > 0 ? plug.Labels.GetValueOrDefault(mac) : null)
                        ?? "";
            rows.Add(new PlugEntry(rows.Count + 1, host, label, mac));
        }
        return rows;
    }

    public string RenamePlug(string selector, string name)
    {
        selector = (selector ?? "").Trim();
        name = (name ?? "").Trim();
        var rows = PlugEntries();
        if (rows.Count == 0)
            return "No plugs are configured yet.";
        if (selector.Length == 0)
            return "Which plug? Use the number from /plugs.";

        var chosen = selector.All(char.IsAsciiDigit)
            ? rows.FirstOrDefault(row => row.Number == int.Parse(selector))
            : null;
        chosen ??= rows.FirstOrDefault(row =>
            row.Host.Equals(selector, StringComparison.OrdinalIgnoreCase));
        chosen ??= rows.FirstOrDefault(row =>
            row.Label.Length > 0 && row.Label.Equals(selector, StringComparison.OrdinalIgnoreCase));
        chosen ??= rows.FirstOrDefault(row =>
            row.Mac.Length > 0 && row.Mac.Equals(selector, StringComparison.OrdinalIgnoreCase));
        if (chosen is null)
            return $"No plug matches <code>{Alert.EscapeHtml(Shorten(selector))}</code>. " +
                   "Send /plugs to see the numbers.";

        var labels = _config.Plug.Labels;
        labels.Remove(chosen.Host);
        if (chosen.Mac.Length > 0)
            labels.Remove(chosen.Mac);

        if (name is "-" or "none" or "clear")
        {
            SaveConfig();
            return $"Done - the name for {chosen.Host} was cleared.";
        }

        name = name[..Math.Min(32, name.Length)];
        labels[chosen.Mac.Length > 0 ? chosen.Mac : chosen.Host] = name;
        SaveConfig();
        _log.Warn($"Plug {chosen.Host} renamed to '{name}'");
        return $"Done - {chosen.Host} is now called <b>{Alert.EscapeHtml(name)}</b>.";
    }

    /// <summary>Probe every configured sensor once, for the tray menu.</summary>
    public string CheckNow()
    {
        var plug = _config.Plug;
        var hosts = plug.AllHosts().ToList();
        if (hosts.Count == 0)
            return "No sensors are configured yet.";
        try
        {
            GroupResult Probe() => new ProbeClient().ProbeGroupAsync(
                hosts, plug.Ports, plug.TimeoutSeconds, plug.PingEnabled,
                plug.Macs, plug.Mac, plug.Labels, detailed: false)
                .GetAwaiter().GetResult();

            var group = Probe();
            if (!group.Reachable && plug.TrackByMac &&
                ProbeClient.NormaliseMac(plug.Mac) is { } mac)
            {
                var moved = new PlugLocator().FindHostByMacAsync(mac)
                    .GetAwaiter().GetResult();
                if (moved is not null &&
                    !hosts.Contains(moved, StringComparer.OrdinalIgnoreCase))
                {
                    hosts.Add(moved);
                    _log.Warn($"Sensor {mac} moved to {moved}; following its MAC");
                    group = Probe();
                }
            }

            var up = group.Results.Count(result => result.Reachable);
            return group.Reachable
                ? $"ONLINE - {up}/{group.Results.Count} sensors answered."
                : "DOWN - no sensor answered (mains power lost?).";
        }
        catch (Exception ex)
        {
            _log.Error("Manual sensor check failed", ex);
            return $"Check failed: {ex.Message}";
        }
    }

    /// <summary>Send a one-off alert through the configured remote channels.</summary>
    public async Task<bool> SendTestNotificationAsync()
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.HasChannels)
            return false;
        var alert = new Alert("UPSGuard test alert",
            $"{Environment.MachineName}: remote alerts are wired up correctly.",
            "info", "test");
        return await dispatcher.SendNowAsync(alert, TimeSpan.FromSeconds(30))
            .ConfigureAwait(false);
    }

    private static string Shorten(string text) => text[..Math.Min(32, text.Length)];

    // -- audio --------------------------------------------------------------- #

    public string AudioList()
    {
        try
        {
            return AudioText(_audio.Snapshot());
        }
        catch (Exception ex)
        {
            _log.Error("Could not list playback devices", ex);
            return $"<b>Audio output</b>\n{Alert.EscapeHtml(ex.Message)}";
        }
    }

    /// <summary>Device labels in the same order as /audio numbers them.</summary>
    public IReadOnlyList<string> AudioDeviceLabels()
    {
        try
        {
            return _audio.Snapshot().Select(device => device.Label).ToList();
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not read playback device names: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    public string AudioSwitch(string token)
    {
        var arg = (token ?? "").Trim();
        try
        {
            var devices = _audio.Snapshot();
            if (arg.Length == 0 || arg.ToLowerInvariant() is "list" or "status" or "devices" or "show")
                return AudioText(devices);

            AudioDevice chosen;
            try
            {
                chosen = _audio.Resolve(devices, arg);
            }
            catch (AudioSwitcher.AudioException ex)
            {
                return $"<b>Audio output</b>\n{Alert.EscapeHtml(ex.Message)}\n\n" + AudioText(devices);
            }

            var roles = _audio.SetDefault(chosen.Id);
            var after = _audio.Snapshot();
            var name = after.FirstOrDefault(device =>
                    device.Id.Equals(chosen.Id, StringComparison.OrdinalIgnoreCase))?.Label
                ?? chosen.Label;
            var header = roles == 3
                ? $"<b>Audio switched to {Alert.EscapeHtml(name)}</b>\n" +
                  "All three roles (Console, Multimedia, Communications) now use it."
                : roles > 0
                    ? $"<b>Only {roles}/3 roles changed</b> for {Alert.EscapeHtml(name)} - " +
                      "the device may be unavailable."
                    : $"<b>Could not switch to {Alert.EscapeHtml(name)}</b> - no role changed.";
            _log.Info($"Playback switched to {name} ({roles}/3 roles)");
            return header + "\n\n" + AudioText(after);
        }
        catch (Exception ex)
        {
            _log.Error("Could not switch playback device", ex);
            return $"<b>Could not switch audio</b>\n{Alert.EscapeHtml(ex.Message)}";
        }
    }

    private static string AudioText(IReadOnlyList<AudioDevice> devices)
    {
        var current = devices.FirstOrDefault(device => device.Current);
        var lines = new List<string>
        {
            "<b>Audio output</b>",
            current is not null
                ? "Current: <b>" + Alert.EscapeHtml(current.Label) + "</b>"
                : "Current: <i>unknown</i>",
        };
        if (devices.Count > 0)
        {
            lines.Add("");
            for (var i = 0; i < devices.Count; i++)
            {
                var device = devices[i];
                var tag = device.Virtual ? " <i>(virtual / remote)</i>" : "";
                var mark = device.Current ? " &lt;- current" : "";
                lines.Add($"{i + 1}. {Alert.EscapeHtml(device.Label)}{tag}{mark}");
            }
        }
        else
        {
            lines.Add("");
            lines.Add("No active playback devices found.");
        }
        lines.Add("");
        lines.Add("Tap a device below to switch, or use <b>Local speaker</b> / <b>Steam stream</b>.");
        return string.Join("\n", lines);
    }

    // -- sessions ------------------------------------------------------------ #

    public string SessionsText()
    {
        try
        {
            var sessions = _sessions.List();
            if (sessions.Count == 0)
                return "Could not read terminal sessions.";
            var lines = new List<string> { "<b>Terminal sessions</b>" };
            foreach (var session in sessions)
            {
                var who = Alert.EscapeHtml(session.User.Length > 0 ? session.User : "-");
                var name = Alert.EscapeHtml(session.WinStation.Length > 0
                    ? session.WinStation
                    : "(none)");
                lines.Add($"• <b>{name}</b> - id {session.Id}, " +
                          $"{(session.State.Length > 0 ? session.State : "?")}, {session.Kind}" +
                          (session.User.Length > 0 ? $", user {who}" : ""));
            }
            if (sessions.Any(s => s.IsRdp && s.IsActive))
            {
                lines.Add("\n<b>RDP is connected</b> - it can break game streams. " +
                          "Tap <b>Fix streams</b> below (or send /rdp fix) to disconnect " +
                          "RDP and repair helpers in one step.");
            }
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            _log.Error("Could not list sessions", ex);
            return $"Could not list sessions: {Alert.EscapeHtml(ex.Message)}";
        }
    }

    public string DisconnectRdp()
    {
        try
        {
            var remote = _sessions.List()
                .Where(session => session.IsRdp && session.IsActive)
                .ToList();
            if (remote.Count == 0)
                return "No active RDP sessions - nothing to disconnect.";

            var done = new List<int>();
            var errors = new List<string>();
            foreach (var session in remote)
            {
                if (_sessions.Disconnect(session.Id))
                    done.Add(session.Id);
                else
                    errors.Add($"session {session.Id} ({session.User})");
            }

            _log.Info("RDP disconnect requested from Telegram");
            if (done.Count > 0 && errors.Count == 0)
            {
                return $"Disconnected {done.Count} RDP session(s) " +
                       $"(id {string.Join(", ", done)}). Apps inside keep running; " +
                       "send /streamfix if streams were misbehaving.";
            }
            var parts = new List<string>();
            if (done.Count > 0)
                parts.Add($"disconnected id {string.Join(", ", done)}");
            if (errors.Count > 0)
                parts.Add("errors: " + string.Join("; ", errors.Take(3)));
            return "Partial result - " + string.Join("; ", parts) + ".";
        }
        catch (Exception ex)
        {
            _log.Error("Could not disconnect RDP", ex);
            return $"Could not disconnect RDP: {Alert.EscapeHtml(ex.Message)}";
        }
    }

    public string RepairStreams() =>
        StreamRepair.RepairStreamsText(() => _sessions.List());

    // -- DND ----------------------------------------------------------------- #

    public string MuteAlarm(double minutes, string mode)
    {
        var until = QuietHours.Mute(minutes, mode);
        _log.Warn($"Local alarm muted: {QuietHours.MuteText()}");
        var what = mode == QuietHours.ModeSilent ? "the PC alarm" : "the PC alarm and toast";
        var verb = mode == QuietHours.ModeSilent ? "is" : "are";
        if (until > 0)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds((long)(until * 1000)).LocalDateTime;
            return $"Done - {what} {verb} muted until {at:HH:mm}.";
        }
        return $"Done - {what} {verb} muted until you turn it back on.";
    }

    public string UnmuteAlarm()
    {
        QuietHours.Clear();
        _log.Warn("Local alarm unmuted");
        return "Done - the PC alarm is back on.";
    }

    public string SetDndSchedule(bool enabled)
    {
        _config.Notify.Dnd.Enabled = enabled;
        SaveConfig();
        return $"Done - {QuietHours.ScheduleText(_config.Notify.Dnd)}.";
    }

    public string SetDndWindow(string start, string end)
    {
        _config.Notify.Dnd.Start = start;
        _config.Notify.Dnd.End = end;
        _config.Notify.Dnd.Enabled = true;
        SaveConfig();
        return $"Done - {QuietHours.ScheduleText(_config.Notify.Dnd)}.";
    }

    public string SetDndMode(string mode)
    {
        mode = (mode ?? "").Trim().ToLowerInvariant();
        if (mode is not (QuietHours.ModeSilent or QuietHours.ModeAll))
            return "That is not a quiet mode - use 'silent' or 'all'.";
        _config.Notify.Dnd.Mode = mode;
        SaveConfig();
        return mode == QuietHours.ModeSilent
            ? "Done - during DND there is no beep, but the toast still appears."
            : "Done - during DND there is no beep and no toast.";
    }

    public string SetDndKeep(bool keep)
    {
        _config.Notify.Dnd.KeepCritical = keep;
        SaveConfig();
        return keep
            ? "Done - a real power cut will still beep during DND."
            : "Done - DND is completely quiet, even during a power cut.";
    }

    // -- alert preview ------------------------------------------------------- #

    public bool ShowTestAlert(int seconds)
    {
        seconds = Math.Clamp(seconds, 3, 120);
        var handler = TestAlertRequested;
        if (handler is null || System.Windows.Application.Current is null)
        {
            _log.Warn("Test alert requested, but no desktop session is available to show it");
            return false;
        }
        var request = new TestAlertRequest(seconds,
            "Test: mains power lost",
            "This is how an outage alert will look.\nPress Cancel to abort the countdown.");
        handler(this, request);
        _log.Info($"Test alert shown for {seconds}s");
        return true;
    }

    /// <summary>Show the local preview and hide it when the timer runs out.</summary>
    public void ShowTestOverlay(int seconds)
    {
        seconds = Math.Clamp(seconds, 3, 120);
        AlertWindow.Show(DateTimeOffset.Now.AddSeconds(seconds),
            "Test: mains power lost",
            "This is how an outage alert will look.\nPress Cancel to abort the countdown.",
            () => RequestCancel("cancelled on screen"));
        _ = Task.Delay(TimeSpan.FromSeconds(seconds + 1.5))
            .ContinueWith(_ => AlertWindow.HideOverlay(), TaskScheduler.Default);
    }

    // -- power actions ------------------------------------------------------- #

    public string PowerAction(string action, int seconds)
    {
        var mode = action.ToLowerInvariant() switch
        {
            "restart" => PowerMode.Restart,
            "sleep" => PowerMode.Sleep,
            "hibernate" => PowerMode.Hibernate,
            _ => PowerMode.Shutdown,
        };
        var label = mode.ToString().ToLowerInvariant();

        if (_scheduler.ShutdownAt is not null)
            _scheduler.Cancel("remote power action");

        if (DryRun)
            return seconds > 0 && mode is PowerMode.Shutdown or PowerMode.Restart
                ? $"DRY RUN: would {label} in {CommandRouter.DurationText(seconds)}."
                : $"DRY RUN: would {label} now.";

        if (mode is PowerMode.Sleep or PowerMode.Hibernate)
        {
            _scheduler.ExecuteNow(mode);
            return $"{mode} requested - this session is about to drop.";
        }

        if (seconds <= 0)
        {
            _scheduler.ExecuteNow(mode);
            return $"{mode} requested - this PC is going down now.";
        }

        _scheduler.Schedule(TimeSpan.FromSeconds(seconds), mode);
        if (_config.Notify.DesktopOverlay)
        {
            var verb = mode == PowerMode.Restart ? "Restarting" : "Shutting down";
            AlertWindow.Show(_scheduler.ShutdownAt,
                $"{verb} - remote request",
                "Requested from your phone.\nPress Cancel to abort, or let it run.",
                () => RemoteCancel(),
                System.Windows.Media.Color.FromRgb(0xB4, 0x53, 0x09));
        }
        return $"{mode} in {CommandRouter.DurationText(seconds)}. " +
               "You will get a final message just before it happens. " +
               "Send /cancel or press Cancel on screen to abort.";
    }

    public string RemoteCancel()
    {
        if (_scheduler.ShutdownAt is not null)
        {
            _scheduler.Cancel("cancelled remotely");
            AlertWindow.HideOverlay();
            _history.Record(HistoryKind.Cancelled, "cancelled remotely");
            return "Outage countdown cancelled - the PC stays on.";
        }

        if (Snapshot.LastGroup is { Reachable: false })
        {
            var snooze = TimeSpan.FromSeconds(_config.Detection.CancelSnoozeSeconds);
            _snoozeUntil = DateTimeOffset.Now + snooze;
            AlertWindow.HideOverlay();
            _log.Warn($"Remote cancel: outage alarms snoozed for {snooze.TotalSeconds:0}s");
            _history.Record(HistoryKind.Cancelled,
                $"outage alarms snoozed for {CommandRouter.DurationText(snooze.TotalSeconds)}");
            return "No countdown is running. New outage alarms are snoozed for " +
                   $"{CommandRouter.DurationText(snooze.TotalSeconds)} - the PC stays on.";
        }

        return "Cancelled. Nothing is scheduled to happen.";
    }

    public string ExecCommand(string command) =>
        CommandRunner.RunForTelegram(command, ReadOnlyExec);

    // -- alert plumbing ------------------------------------------------------ #

    private void OnOutage(object? sender, OutageEventArgs e)
    {
        if (_scheduler.ShutdownAt is not null)
        {
            _log.Warn("Outage still active - a countdown is already running");
            return;
        }
        if (DateTimeOffset.Now < _snoozeUntil)
        {
            _log.Warn("Outage alarm suppressed by a recent remote cancel");
            return;
        }

        var names = string.Join(", ", e.Group.Results.Select(e.Group.NameFor));
        var delay = TimeSpan.FromSeconds(_config.Shutdown.DelaySeconds);
        var message =
            $"POWER LOST\n{names} unreachable ({e.Reason}).\n" +
            (TimerEnabled
                ? $"Shutdown in {delay.TotalMinutes:0.#} min. Send /cancel to stop it."
                : "Auto-shutdown is OFF - the PC will stay on.");
        _log.Warn(message.Replace("\n", " "));

        Announce("POWER LOST", message, "critical", "outage", allowCancel: true, critical: true);
        _history.Record(HistoryKind.Outage,
            $"{names} unreachable ({e.Reason})");
        if (TimerEnabled)
            _scheduler.Schedule(delay);
        else
            _log.Warn("Auto-shutdown timer is off - refusing to power down");

        if (_config.Notify.DesktopOverlay)
        {
            if (TimerEnabled)
            {
                AlertWindow.Show(_scheduler.ShutdownAt,
                    "Mains power lost - running on UPS",
                    $"{HostName} will shut down in {CommandRouter.DurationText(delay.TotalSeconds)}.\n" +
                    "Save your work now. Press Cancel to abort.",
                    () => RequestCancel("cancelled on screen"));
            }
            else
            {
                AlertWindow.Show(null,
                    "Mains power lost - timer OFF",
                    $"{HostName} is on UPS battery.\n" +
                    "Auto-shutdown is disabled, so nothing will power off. Save your work.",
                    () => RequestCancel("dismissed on screen"),
                    countdown: false);
            }
        }
    }

    private void OnRestore(object? sender, RestoreEventArgs e)
    {
        var message = $"POWER RESTORED after {e.OutageDuration.TotalSeconds:0}s. " +
                      "All monitored devices are reachable again.";
        _log.Info(message);
        if (_config.Shutdown.CancelOnRestore && _scheduler.ShutdownAt is not null)
            _scheduler.Cancel("power restored");
        _history.Record(HistoryKind.Restored, message, e.OutageDuration.TotalSeconds);
        AlertWindow.HideOverlay();
        Announce("POWER RESTORED", message, "info", "restore", critical: false);
    }

    private void OnPartialAlert(object? sender, IReadOnlyList<string> names)
    {
        var message = $"PARTIAL OUTAGE\n{string.Join(", ", names)} unreachable, " +
                      "but other devices are still up. Not shutting down.";
        _log.Warn(message.Replace("\n", " "));
        _history.Record(HistoryKind.Partial, message.Replace("\n", " "));
        Announce("PARTIAL OUTAGE", message, "warning", "warning", critical: false);
    }

    private void OnPowerActionStarting(object? sender, PowerMode mode)
    {
        if (_farewellSent)
            return; // already announced (a retry of a refused action)
        _exitReason = mode.ToString().ToLowerInvariant();
        ExitMarkerStore.Write(true, _exitReason);
        _history.Record(HistoryKind.PowerAction, _exitReason);
        _farewellSent = true;
        AlertWindow.HideOverlay();
        if (_config.Notify.AnnounceShutdown)
            SendFarewell(_exitReason);
    }

    /// <summary>Windows itself is ending the session.</summary>
    private void OnSessionEnd(string reason)
    {
        if (_farewellSent)
        {
            _log.Info($"Session end ({reason}) already announced - no second message");
            return;
        }
        if (reason == "closeapp")
            return;
        _exitReason = reason;
        if (!_config.Notify.AnnounceSessionEnd)
            return;
        SendFarewell(reason == "logoff" ? "logoff" : reason == "sleep" ? "sleep" : "windows");
    }

    private void OnSessionEndCancelled()
    {
        _farewellSent = false;
        _log.Info("The announced shutdown was aborted - a later one will speak again");
    }

    private void SendFarewell(string action)
    {
        _farewellSent = true;
        var host = HostName;
        var (title, message) = action switch
        {
            "restart" => ("Restarting now",
                $"{host}: rebooting now. You can reconnect in a minute or two."),
            "sleep" => ("Sleeping now",
                $"{host}: suspending now. The PC is unreachable until it wakes."),
            "hibernate" => ("Hibernating now",
                $"{host}: hibernating now. The PC stays off until it is woken."),
            "logoff" => ("Session ending",
                $"{host}: the Windows session is signing out. The PC stays on, " +
                "but UPSGuard stops until you sign back in."),
            "windows" => ("PC is shutting down",
                $"{host}: Windows is shutting this PC down now (Start menu, an " +
                "update or another app)."),
            _ => ("Shutting down now",
                $"{host}: power did not return. The PC is going down now."),
        };

        var alert = new Alert(title, message, "critical",
            action is "sleep" or "hibernate" ? "sleep" : "shutdown");
        try
        {
            _dispatcher?.SendNowAsync(alert, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not send the farewell message: {ex.Message}");
        }
    }

    /// <summary>
    /// Deliver remotely, then decide about the PC's own alarm. Telegram and the
    /// other channels are never muted; only the local beep/toast obey DND.
    /// </summary>
    private void Announce(
        string title, string message, string severity, string eventName,
        bool allowCancel = false, bool critical = false)
    {
        _dispatcher?.Send(new Alert(title, message, severity, eventName, allowCancel));

        var action = QuietHours.ActionFor(_config.Notify.Dnd, critical);
        if (action == AlarmAction.Drop)
        {
            _log.Info("DND is fully silent - no local toast or beep");
            return;
        }
        AlertRaised?.Invoke(this, $"{title}\n{message}");
        if (action == AlarmAction.Normal)
            _ = BeepAsync();
        else
            _log.Info("DND is silent - toast shown without the beep");
    }

    private async Task FlushSpoolAsync()
    {
        try
        {
            var delivered = await _dispatcher!.FlushSpoolAsync(_cts.Token).ConfigureAwait(false);
            if (delivered > 0)
                _log.Info($"{delivered} queued alert(s) delivered");
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not flush the alert outbox: {ex.Message}");
        }
    }

    private async Task AnnounceStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token).ConfigureAwait(false);
            var text = $"{HostName}: monitoring started (UPSGuard {Version}). " +
                       "Send /status for plugs and state.";

            var notes = Changelog.NotesForNewVersion(Version);
            if (notes.Count > 0)
            {
                text += $"\n\nWhat's new in {Version}:\n" +
                        string.Join("\n", notes.Select(line => $"- {line}"));
            }

            var previous = ExitMarkerStore.DescribePrevious(_previousExit);
            if (previous.Length > 0)
            {
                text += "\n" + previous;
                if (previous.Contains("NO CLEAN SHUTDOWN", StringComparison.Ordinal))
                    _log.Warn($"Previous run ended without a clean shutdown: {previous}");
            }
            _dispatcher?.Send(new Alert("UPSGuard is running", text, "info", "startup"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Error("Startup announcement failed", ex);
        }
    }

    private Task BeepAsync()
    {
        var seconds = _config.Notify.BeepSeconds;
        if (seconds <= 0)
            return Task.CompletedTask;
        return Task.Run(async () =>
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until && !_cts.IsCancellationRequested)
            {
                try
                {
                    Console.Beep(880, 300);
                }
                catch (Exception)
                {
                }
                try
                {
                    await Task.Delay(500, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    public void Dispose()
    {
        _reloadTimer?.Dispose();
        _heartbeatTimer?.Dispose();
        _updateTimer?.Dispose();
        _spoolTimer?.Dispose();
        _sessionWatcher?.Dispose();
        _cts.Dispose();
        _bot?.Dispose();
        _telegramClient?.Dispose();
        _scheduler.Dispose();
    }
}
