using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UPSGuard.Core.Boot;

/// <summary>
/// Elevated helper for the parts of the install that need administrator rights:
/// registering the SYSTEM boot task and the watchdog task, and removing them
/// again (an uninstall runs this as the normal user, so it re-launches itself
/// through UAC).
/// </summary>
public static class BootInstaller
{
    /// <summary>Register the boot + watchdog tasks. Requires an elevated token.</summary>
    public static bool Install(string? exePath = null, string? dataDir = null)
    {
        exePath ??= Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
        dataDir ??= AppPaths.DataDir;

        // A leftover SYSTEM monitor from an older build must not fight the new one.
        StopHeadlessMonitor();
        ScheduledTasks.RemoveLegacyTasks();

        var boot = ScheduledTasks.InstallBootTask(exePath, dataDir);
        var watchdog = ScheduledTasks.InstallWatchdogTask(exePath, dataDir);
        return boot && watchdog;
    }

    /// <summary>Remove every task UPSGuard can create. Requires an elevated token.</summary>
    public static bool Remove(string? dataDir = null)
    {
        dataDir ??= AppPaths.DataDir;
        StopHeadlessMonitor();
        ScheduledTasks.RemoveLegacyTasks();
        var boot = ScheduledTasks.RemoveBootTask();
        var watchdog = ScheduledTasks.RemoveWatchdogTask();
        return boot && watchdog;
    }

    /// <summary>True when this process is running with an elevated token.</summary>
    public static bool IsElevated()
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
                return false;
            try
            {
                if (!GetTokenInformation(token, TokenElevation, out var elevation,
                        Marshal.SizeOf<TokenElevationInfo>(), out _))
                    return false;
                return elevation.TokenIsElevated != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>End a boot monitor left behind by a previous install or crash.</summary>
    public static void StopHeadlessMonitor()
    {
        try
        {
            var file = BootCoordinator.Read(AppPaths.HeadlessFile);
            if (file.Pid <= 0)
                return;
            if (!BootCoordinator.PidAlive(file.Pid))
            {
                BootCoordinator.RemoveOwn(AppPaths.HeadlessFile);
                return;
            }
            using var process = Process.GetProcessById(file.Pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
            Log.Info($"Stopped the leftover boot monitor (pid {file.Pid})");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                       System.ComponentModel.Win32Exception or NotSupportedException)
        {
            Log.Warn($"Could not stop the leftover boot monitor: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(AppPaths.HeadlessFile))
                    File.Delete(AppPaths.HeadlessFile);
            }
            catch (IOException)
            {
            }
        }
    }

    // -- token query --------------------------------------------------------- #

    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevationInfo
    {
        public int TokenIsElevated;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr token, int infoClass, out TokenElevationInfo info, int length, out int returned);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly Log Log = new();
}
