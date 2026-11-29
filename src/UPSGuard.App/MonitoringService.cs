using System.IO;
using UPSGuard.Core;
using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Power;
using UPSGuard.Core.Probe;
using UPSGuard.Core.Telegram;

namespace UPSGuard.App;

/// <summary>
/// Wires the pieces together: probe loop, shutdown countdown, Telegram alerts
/// and commands, tray notifications.
/// </summary>
public sealed class MonitoringService : IBotHost, IDisposable
{
    private readonly Log _log;
    private readonly UPSGuard.Core.Detection.Monitor _monitor;
    private readonly PowerScheduler _scheduler;
    private readonly CancellationTokenSource _cts = new();
    private TelegramClient? _telegramClient;
    private TelegramBot? _bot;
    private Task? _monitorTask;
    private Task? _botTask;
    private AppConfig _config;

    public MonitoringService(AppConfig config, Log log)
    {
        _config = config;
        _log = log;
        _monitor = new UPSGuard.Core.Detection.Monitor(config, log);
        _scheduler = new PowerScheduler(config.Shutdown, log);

        _monitor.SnapshotChanged += (_, snapshot) => SnapshotChanged?.Invoke(this, snapshot);
        _monitor.OutageDetected += OnOutage;
        _monitor.PowerRestored += OnRestore;
        _monitor.PartialAlert += OnPartialAlert;
        _scheduler.ShutdownScheduled += (_, at) => ShutdownChanged?.Invoke(this, at);
    }

    public event EventHandler<MonitorSnapshot>? SnapshotChanged;
    public event EventHandler<DateTimeOffset?>? ShutdownChanged;
    public event EventHandler<string>? AlertRaised;

    public MonitorSnapshot Snapshot => _monitor.Snapshot;
    public string Version => AppPaths.AppVersion;
    public bool MonitoringPaused => File.Exists(AppPaths.PausedFile);
    public DateTimeOffset? ShutdownAt => _scheduler.ShutdownAt;

    public void Start()
    {
        AppPaths.EnsureDirs();
        File.Delete(AppPaths.ExitFile);

        _monitorTask = Task.Run(() => _monitor.RunAsync(_cts.Token));

        if (_config.Notify.Channels.Telegram.IsConfigured)
        {
            _telegramClient = new TelegramClient(_config.Notify.Channels.Telegram.BotToken);
            _bot = new TelegramBot(_telegramClient, _config.Notify.Channels.Telegram, this, _log);
            _botTask = Task.Run(() => _bot.RunAsync(_cts.Token));
        }
        else
        {
            _log.Info("Telegram is not configured - alerts and commands are off");
        }

        if (_config.Notify.AnnounceStartup)
            _ = AnnounceStartupAsync();
    }

    public void Stop()
    {
        File.WriteAllText(AppPaths.ExitFile, DateTime.Now.ToString("O"));
        _cts.Cancel();
        _scheduler.Cancel("app exiting");
        try
        {
            Task.WaitAll(new[] { _monitorTask, _botTask }.Where(t => t is not null).ToArray()!,
                TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }

    public void ApplyConfig(AppConfig config)
    {
        _config = config;
        _monitor.UpdateConfig(config);
        _scheduler.UpdateConfig(config.Shutdown);
    }

    public void RequestCancel(string reason)
    {
        File.WriteAllText(AppPaths.CancelFile, reason);
        _scheduler.Cancel(reason);
    }

    public void RequestPause()
    {
        AppPaths.EnsureDirs();
        File.WriteAllText(AppPaths.PausedFile, DateTime.Now.ToString("O"));
        _log.Warn("Monitoring paused by the user");
    }

    public void RequestResume()
    {
        if (File.Exists(AppPaths.PausedFile))
            File.Delete(AppPaths.PausedFile);
        _log.Info("Monitoring resumed");
    }

    private void OnOutage(object? sender, OutageEventArgs e)
    {
        var names = string.Join(", ", e.Group.Results.Select(e.Group.NameFor));
        var delay = TimeSpan.FromSeconds(_config.Shutdown.DelaySeconds);
        var message =
            $"POWER LOST\n{names} unreachable ({e.Reason}).\n" +
            $"Shutdown in {delay.TotalMinutes:0.#} min. Send /cancel to stop it.";
        _log.Warn(message.Replace("\n", " "));

        AlertRaised?.Invoke(this, message);
        _ = SendAsync(message);
        _ = BeepAsync();
        _scheduler.Schedule(delay);
    }

    private void OnRestore(object? sender, RestoreEventArgs e)
    {
        var message = $"POWER RESTORED after {e.OutageDuration.TotalSeconds:0}s. " +
                      "All monitored devices are reachable again.";
        _log.Info(message);
        if (_config.Shutdown.CancelOnRestore && _scheduler.ShutdownAt is not null)
            _scheduler.Cancel("power restored");
        AlertRaised?.Invoke(this, message);
        _ = SendAsync(message);
    }

    private void OnPartialAlert(object? sender, IReadOnlyList<string> names)
    {
        var message = $"PARTIAL OUTAGE\n{string.Join(", ", names)} unreachable, " +
                      "but other devices are still up. Not shutting down.";
        _log.Warn(message.Replace("\n", " "));
        AlertRaised?.Invoke(this, message);
        _ = SendAsync(message);
    }

    private async Task AnnounceStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var hosts = string.Join(", ", _config.Plug.AllHosts());
            await SendAsync($"UPSGuard {Version} started.\nMonitoring: {hosts}\n" +
                            $"Shutdown delay: {_config.Shutdown.DelaySeconds / 60:0.#} min")
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("Startup announcement failed", ex);
        }
    }

    private async Task SendAsync(string text)
    {
        if (_telegramClient is null || !_config.Notify.Channels.Telegram.IsConfigured)
            return;
        try
        {
            var ok = await _telegramClient
                .SendMessageAsync(_config.Notify.Channels.Telegram.ChatId, text)
                .ConfigureAwait(false);
            if (!ok)
                _log.Warn("Telegram rejected the alert");
        }
        catch (Exception ex)
        {
            _log.Error("Telegram alert failed", ex);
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
                Console.Beep(880, 300);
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
        _cts.Dispose();
        _bot?.Dispose();
        _telegramClient?.Dispose();
        _scheduler.Dispose();
    }
}

