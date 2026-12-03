using System.Threading;
using UPSGuard.Core.Boot;

namespace UPSGuard.Core.Watchdog;

public enum WatchdogDecision
{
    Start,
    SkipNoExe,
    SkipExitRequested,
    SkipRunning,
}

/// <summary>
/// Liveness watchdog run by the scheduled task every few minutes. It restarts
/// the headless monitor only when it is genuinely gone: the exe exists, the
/// user did not ask to exit, and no tray or boot monitor owns the watcher.
/// </summary>
public static class Watchdog
{
    public static WatchdogDecision Decide(bool exitRequested, bool running, bool exeExists)
    {
        if (!exeExists)
            return WatchdogDecision.SkipNoExe;
        if (exitRequested)
            return WatchdogDecision.SkipExitRequested;
        if (running)
            return WatchdogDecision.SkipRunning;
        return WatchdogDecision.Start;
    }

    /// <summary>True when another process owns the app's named mutex.</summary>
    public static bool InstanceRunning(string? mutexName = null)
    {
        try
        {
            using var mutex = Mutex.OpenExisting(mutexName ?? AppPaths.SingleInstanceName());
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Cannot inspect it - assume alive rather than double-start.
            return true;
        }
    }

    public static int Run(string? exePath = null)
    {
        exePath ??= Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
        if (!File.Exists(exePath))
            return 0;

        // The watchdog runs as SYSTEM in session 0. The single-instance mutex is
        // session-local, so it cannot see a tray app running in the user's
        // session. Ask the cross-session coordinator instead: it skips when a
        // tray or headless monitor already owns the watcher, or when the user
        // explicitly asked UPSGuard to exit.
        if (!BootCoordinator.ShouldStartHeadless(out _))
            return 0;

        var started = BootCoordinator.StartHeadless(exePath, AppPaths.DataDir);
        Note(started
            ? "UPSGuard was not running - started the headless monitor"
            : "Could not start the headless monitor");
        return started ? 0 : 1;
    }

    private static void Note(string text)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            File.AppendAllText(
                Path.Combine(AppPaths.LogDir, "watchdog.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }
}
