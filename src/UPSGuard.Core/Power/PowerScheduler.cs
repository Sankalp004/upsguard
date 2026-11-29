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
    private ShutdownConfig _config;

    public PowerScheduler(ShutdownConfig config, Log log)
    {
        _config = config;
        _log = log;
    }

    public DateTimeOffset? ShutdownAt { get; private set; }
    public event EventHandler<DateTimeOffset?>? ShutdownScheduled;

    public void UpdateConfig(ShutdownConfig config)
    {
        lock (_gate)
            _config = config;
    }

    public void Schedule(TimeSpan delay)
    {
        Cancel("rescheduled");
        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _countdown = cts;
            ShutdownAt = DateTimeOffset.Now + delay;
        }
        _log.Warn($"Shutdown scheduled in {delay.TotalSeconds:0}s");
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
                if (File.Exists(AppPaths.CancelFile) || File.Exists(AppPaths.TimerOffFile))
                {
                    Cancel(File.Exists(AppPaths.CancelFile)
                        ? "cancel.request file"
                        : "timer.off file");
                    return;
                }
                var remaining = end - DateTimeOffset.Now;
                await Task.Delay(remaining > TimeSpan.FromSeconds(1)
                    ? TimeSpan.FromSeconds(1)
                    : remaining, token).ConfigureAwait(false);
            }

            if (File.Exists(AppPaths.CancelFile))
            {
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
        lock (_gate)
        {
            cts = _countdown;
            _countdown = null;
            if (ShutdownAt is not null)
                _log.Info($"Shutdown cancelled ({reason})");
            ShutdownAt = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        ShutdownScheduled?.Invoke(this, null);
    }

    private void Execute()
    {
        ShutdownConfig config;
        lock (_gate)
        {
            config = _config;
            _countdown = null;
            ShutdownAt = null;
        }
        ShutdownScheduled?.Invoke(this, null);

        var mode = Enum.TryParse<PowerMode>(config.Mode, true, out var parsed)
            ? parsed
            : PowerMode.Shutdown;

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

        var (file, args) = mode switch
        {
            PowerMode.Restart => ("shutdown.exe", $"/r /t 0{(config.Force ? " /f" : "")}"),
            PowerMode.Sleep => ("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0"),
            PowerMode.Hibernate => ("shutdown.exe", "/h"),
            _ => ("shutdown.exe", $"/s /t 0{(config.Force ? " /f" : "")}"),
        };

        if (IsDryRun())
        {
            _log.Warn($"DRY RUN: would execute {file} {args}");
            return;
        }

        try
        {
            _log.Warn($"Executing {file} {args}");
            Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                CreateNoWindow = true,
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            _log.Error($"Could not run {file}", ex);
        }
    }

    private static bool IsDryRun()
    {
        try
        {
            var config = Config.ConfigStore.Load();
            return config.DryRun;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose() => Cancel("shutting down");
}
