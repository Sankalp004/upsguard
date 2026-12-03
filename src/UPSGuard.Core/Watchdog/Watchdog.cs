using System.Diagnostics;
using System.Threading;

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
/// the app only when it is genuinely gone: the exe exists, the user did not ask
/// to exit, and no other instance owns the single-instance mutex.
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
        var decision = Decide(
            File.Exists(AppPaths.ExitFile),
            InstanceRunning(),
            File.Exists(exePath));
        if (decision != WatchdogDecision.Start)
            return 0;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                // The watchdog runs as SYSTEM in session 0, where a tray app can
                // never be seen. Start the headless monitor instead; the real
                // tray app takes over as soon as the user signs in.
                Arguments = "--boot",
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Note("UPSGuard was not running - restarted it");
        }
        catch (Exception ex)
        {
            Note($"Could not restart UPSGuard: {ex.Message}");
        }
        return 0;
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
