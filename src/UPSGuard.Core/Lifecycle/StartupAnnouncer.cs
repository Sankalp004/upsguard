using System.Globalization;
using System.Text.Json;
using UPSGuard.Core.Boot;

namespace UPSGuard.Core.Lifecycle;

/// <summary>
/// "UPSGuard is running" belongs to a boot, not to a process.
///
/// Windows can start the boot monitor more than once in one boot - a second
/// update reboot, a task re-run, a watchdog restart - and every start used to
/// send its own Telegram message. This remembers which boot was announced, so
/// the later starts stay quiet while a real reboot announces again.
/// </summary>
public static class StartupAnnouncer
{
    /// <summary>
    /// Two starts within this many seconds are treated as the same boot, which
    /// matches how BootCoordinator decides that a pid file belongs to this boot.
    /// </summary>
    private const double SameBootToleranceSeconds = 120.0;

    private static string DefaultMarkerFile => Path.Combine(AppPaths.RuntimeDir, "startup-announced.json");

    /// <summary>
    /// True when this boot has not announced itself yet. Records the claim, so
    /// the next start in the same boot returns false.
    /// </summary>
    public static bool AnnounceThisBoot(string? markerFile = null, double? bootSeconds = null)
    {
        var file = markerFile ?? DefaultMarkerFile;
        var boot = bootSeconds ?? BootCoordinator.BootTime();
        try
        {
            if (boot is not null && AlreadyAnnounced(file, boot.Value))
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var payload = boot is null
                ? "{}"
                : $"{{\"boot\":{boot.Value.ToString("0.###", CultureInfo.InvariantCulture)}}}";
            File.WriteAllText(file, payload + Environment.NewLine);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An IO problem must never silence the startup message.
            return true;
        }
    }

    /// <summary>Forget the current boot's announcement (used by tests).</summary>
    public static void Reset(string? markerFile = null)
    {
        try
        {
            File.Delete(markerFile ?? DefaultMarkerFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool AlreadyAnnounced(string file, double boot)
    {
        if (!File.Exists(file))
            return false;
        try
        {
            var text = File.ReadAllText(file).Trim();
            if (text.Length == 0)
                return false;
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("boot", out var value) ||
                !value.TryGetDouble(out var recorded))
                return false;
            return Math.Abs(recorded - boot) <= SameBootToleranceSeconds;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
