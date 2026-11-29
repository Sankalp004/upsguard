using System.Security.Cryptography;
using System.Text;

namespace UPSGuard.Core;

/// <summary>
/// Filesystem layout for UPSGuard.
///
/// Installed copies keep config, logs and runtime state under
/// %LOCALAPPDATA%\UPSGuard because Program Files is not writable. Set
/// UPSGUARD_DATA to point a development run somewhere else.
/// </summary>
public static class AppPaths
{
    public const string AppName = "UPSGuard";
    public const string AppVersion = "1.2.3";

    public static string InstallDir { get; } =
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    public static string DataDir { get; } = ResolveDataDir();

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string LogFile => Path.Combine(LogDir, "upsguard.log");
    public static string RuntimeDir => Path.Combine(DataDir, "runtime");
    public static string StateFile => Path.Combine(RuntimeDir, "state.json");
    public static string CancelFile => Path.Combine(RuntimeDir, "cancel.request");
    public static string PausedFile => Path.Combine(RuntimeDir, "monitoring.paused");
    public static string TimerOffFile => Path.Combine(RuntimeDir, "timer.off");
    public static string ReloadFile => Path.Combine(RuntimeDir, "reload.request");
    public static string ExitFile => Path.Combine(RuntimeDir, "exit.requested");
    public static string VersionFile => Path.Combine(RuntimeDir, "last-version.txt");

    private static string ResolveDataDir()
    {
        var over = Environment.GetEnvironmentVariable("UPSGUARD_DATA");
        if (!string.IsNullOrWhiteSpace(over))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(over));

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, AppName);
    }

    /// <summary>
    /// Named mutex shared by the app and the watchdog's liveness check. Scoped
    /// to the data directory so a dev checkout cannot block the installed app.
    /// </summary>
    public static string SingleInstanceName()
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(DataDir.ToLowerInvariant()));
        return $@"Local\UPSGuard.{Convert.ToHexString(hash)[..12].ToLowerInvariant()}";
    }

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(RuntimeDir);
    }
}
