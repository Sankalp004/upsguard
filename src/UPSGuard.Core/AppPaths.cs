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
    public const string AppVersion = "1.5.1";

    public static string InstallDir { get; } =
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    public static string DataDir { get; } = ResolveDataDir();

    public static string ConfigFile { get; private set; } = Path.Combine(DataDir, "config.json");

    /// <summary>Point `--config` at another file without moving the data folder.</summary>
    public static void UseConfigFile(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            ConfigFile = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
    }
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
    public static string HeadlessFile => Path.Combine(RuntimeDir, "boot-monitor.json");
    public static string UiFile => Path.Combine(RuntimeDir, "tray-app.json");
    public static string TakeoverFile => Path.Combine(RuntimeDir, "takeover.request");
    public static string ShowFile => Path.Combine(RuntimeDir, "show.request");
    public static string SettingsFile => Path.Combine(RuntimeDir, "settings.request");
    public static string QuietFile => Path.Combine(RuntimeDir, "quiet.json");
    public static string OutboxFile => Path.Combine(RuntimeDir, "outbox.jsonl");
    public static string LastExitFile => Path.Combine(RuntimeDir, "last-exit.json");
    public static string HistoryFile => Path.Combine(RuntimeDir, "history.jsonl");
    public static string UpdateCacheFile => Path.Combine(RuntimeDir, "update-check.json");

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
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(DataDir));
        return $@"Local\UPSGuard.{Convert.ToHexString(hash)[..12].ToLowerInvariant()}";
    }

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(RuntimeDir);
    }
}
