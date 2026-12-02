using System.Diagnostics;
using UPSGuard.Core.Config;

namespace UPSGuard.Core.Power;

public enum PowerMode
{
    Shutdown,
    Restart,
    Sleep,
    Hibernate,
    None,
}

/// <summary>
/// Runs the shutdown countdown. Cancel is honoured until the final moment, and
/// the runtime "cancel.request" file works even when the UI is unresponsive.
/// </summary>
public sealed class PowerScheduler : IDisposable
{
    private readonly Log _log;
    private readonly object _gate = new();
    private CancellationTokenSource? _countdown;
    private CancellationTokenSource? _retry;
    private ShutdownConfig _config;
    private PowerMode? _scheduledMode;
    private int _attempts;

    public PowerScheduler(ShutdownConfig config, Log log)
    {
        _config = config;
        _log = log;
    }

    public DateTimeOffset? ShutdownAt { get; private set; }
    public bool DryRun { get; set; }
    public event EventHandler<DateTimeOffset?>? ShutdownScheduled;
    public event EventHandler<PowerMode>? PowerActionStarting;

    public void UpdateConfig(ShutdownConfig config)
    {
        lock (_gate)
            _config = config;
    }

    public void Schedule(TimeSpan delay) => Schedule(delay, null);

    /// <summary>Run a specific action after the delay (e.g. a /shutdown from Telegram).</summary>
    public void Schedule(TimeSpan delay, PowerMode? mode)
    {
        Cancel("rescheduled");
        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _countdown = cts;
            _scheduledMode = mode;
            _attempts = 0;
            ShutdownAt = DateTimeOffset.Now + delay;
        }
        _log.Warn($"{mode?.ToString().ToLowerInvariant() ?? "shutdown"} scheduled in " +
                  $"{delay.TotalSeconds:0}s");
        ShutdownScheduled?.Invoke(this, ShutdownAt);
        _ = CountdownAsync(cts.Token);
    }

    private async Task CountdownAsync(CancellationToken token)
    {
        try
        {
            var end = ShutdownAt!.Value;
            while (DateTimeOffset.Now < end)
            {
                if (File.Exists(AppPaths.CancelFile))
                {
                    try
                    {
                        File.Delete(AppPaths.CancelFile);
                    }
                    catch (IOException)
                    {
                    }
                    Cancel("cancel.request file");
                    return;
                }
                if (File.Exists(AppPaths.TimerOffFile))
                {
                    Cancel("timer.off file");
                    return;
                }
                var remaining = end - DateTimeOffset.Now;
                await Task.Delay(remaining > TimeSpan.FromSeconds(1)
                    ? TimeSpan.FromSeconds(1)
                    : remaining, token).ConfigureAwait(false);
            }

            if (File.Exists(AppPaths.CancelFile))
            {
                try
                {
                    File.Delete(AppPaths.CancelFile);
                }
                catch (IOException)
                {
                }
                Cancel("cancel.request file");
                return;
            }
            Execute();
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user or a restore.
        }
    }

    public void Cancel(string reason)
    {
        CancellationTokenSource? cts;
        CancellationTokenSource? retry;
        lock (_gate)
        {
            cts = _countdown;
            _countdown = null;
            _scheduledMode = null;
            retry = _retry;
            _retry = null;
            if (ShutdownAt is not null)
                _log.Info($"Shutdown cancelled ({reason})");
            ShutdownAt = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        retry?.Cancel();
        retry?.Dispose();
        ShutdownScheduled?.Invoke(this, null);
    }

    private void Execute()
    {
        ShutdownConfig config;
        PowerMode? scheduled;
        lock (_gate)
        {
            config = _config;
            scheduled = _scheduledMode;
            _scheduledMode = null;
            _countdown = null;
            ShutdownAt = null;
        }
        ShutdownScheduled?.Invoke(this, null);

        var mode = scheduled ??
                   (Enum.TryParse<PowerMode>(config.Mode, true, out var parsed)
                       ? parsed
                       : PowerMode.Shutdown);

        ExecuteMode(mode, config);
    }

    public void ExecuteNow(PowerMode mode)
    {
        ShutdownConfig config;
        CancellationTokenSource? retry;
        lock (_gate)
        {
            config = _config;
            retry = _retry;
            _retry = null;
            _attempts = 0;
        }
        retry?.Cancel();
        retry?.Dispose();
        ExecuteMode(mode, config);
    }

    private void ExecuteMode(PowerMode mode, ShutdownConfig config)
    {
        if (mode == PowerMode.None)
        {
            _log.Warn("Outage confirmed but shutdown.mode is 'none' - staying on");
            return;
        }

        foreach (var command in config.PreShutdownCommands)
        {
            try
            {
                _log.Info($"Pre-shutdown command: {command}");
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c " + command,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                process?.WaitForExit(30_000);
            }
            catch (Exception ex)
            {
                _log.Error($"Pre-shutdown command failed: {command}", ex);
            }
        }

        var action = mode switch
        {
            PowerMode.Restart => NativePower.Action.Restart,
            PowerMode.Sleep => NativePower.Action.Sleep,
            PowerMode.Hibernate => NativePower.Action.Hibernate,
            _ => NativePower.Action.Shutdown,
        };

        if (DryRun)
        {
            _log.Warn($"DRY RUN: would {action.ToString().ToLowerInvariant()}");
            return;
        }

        PowerActionStarting?.Invoke(this, mode);
        var grace = (int)Math.Max(0, config.FinalGraceSeconds);
        _log.Warn($"Executing {action.ToString().ToLowerInvariant()} (grace {grace}s)");
        if (NativePower.Initiate(action, config.Force, config.Comment, grace))
        {
            lock (_gate)
                _attempts = 0;
            return;
        }

        int attempts;
        lock (_gate)
        {
            _attempts++;
            attempts = _attempts;
        }
        if (attempts < 3)
        {
            _log.Error($"Windows refused to {action.ToString().ToLowerInvariant()} - " +
                       $"retrying in 60s ({attempts}/3)");
            ScheduleRetry(mode, config);
        }
        else
        {
            _log.Error("Giving up after 3 failed shutdown attempts");
            lock (_gate)
                _attempts = 0;
        }
    }

    /// <summary>
    /// Retry a refused power action after 60s, up to 3 attempts (Python parity).
    /// Honours cancel.request and timer.off while waiting.
    /// </summary>
    private void ScheduleRetry(PowerMode mode, ShutdownConfig config)
    {
        var retry = new CancellationTokenSource();
        lock (_gate)
            _retry = retry;
        Task.Delay(TimeSpan.FromSeconds(60), retry.Token)
            .ContinueWith(_ =>
            {
                if (retry.IsCancellationRequested)
                    return;
                if (File.Exists(AppPaths.CancelFile))
                {
                    try { File.Delete(AppPaths.CancelFile); } catch (IOException) { }
                    _log.Info("Power action retry aborted (cancel.request file)");
                    return;
                }
                if (File.Exists(AppPaths.TimerOffFile))
                {
                    _log.Info("Power action retry aborted (timer.off file)");
                    return;
                }
                ExecuteMode(mode, config);
            });
    }

    public void Dispose() => Cancel("shutting down");
}
