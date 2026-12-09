using System.Text.Json;
using UPSGuard.Core.Boot;

namespace UPSGuard.Core.Lifecycle;

/// <summary>The how-did-the-last-run-end marker stored in runtime/last-exit.json.</summary>
public sealed record ExitMarker(
    bool Clean,
    string Reason,
    DateTimeOffset? Started,
    DateTimeOffset? At)
{
    public static readonly ExitMarker Empty = new(false, "", null, null);
}

/// <summary>
/// Reads and writes runtime/last-exit.json. The marker is written as
/// "running" at startup, refreshed as a heartbeat, and flipped to clean on a
/// normal exit or on a power action UPSGuard itself started. Anything else -
/// Windows Update, the Start menu, a crash - leaves clean=false, and the next
/// start can say the PC went down without a clean shutdown.
/// </summary>
public static class ExitMarkerStore
{
    public static ExitMarker? Read()
    {
        try
        {
            if (!File.Exists(AppPaths.LastExitFile))
                return null;
            var text = File.ReadAllText(AppPaths.LastExitFile);
            var root = JsonDocument.Parse(text).RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var clean = root.TryGetProperty("clean", out var cleanValue) &&
                        cleanValue.ValueKind is JsonValueKind.True;
            var reason = root.TryGetProperty("reason", out var reasonValue) &&
                         reasonValue.ValueKind == JsonValueKind.String
                ? reasonValue.GetString() ?? ""
                : "";
            return new ExitMarker(
                clean,
                reason,
                ParseTime(root, "started"),
                ParseTime(root, "at"));
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static void Write(bool clean, string reason, bool newRun = false)
    {
        try
        {
            var previous = Read() ?? ExitMarker.Empty;
            var now = DateTimeOffset.Now;
            var payload = new Dictionary<string, object>
            {
                ["clean"] = clean,
                ["reason"] = reason,
                ["started"] = (newRun || previous.Started is null
                    ? now
                    : previous.Started.Value).ToString("yyyy-MM-ddTHH:mm:ss"),
                ["at"] = now.ToString("yyyy-MM-ddTHH:mm:ss"),
            };
            AppPaths.EnsureDirs();
            File.WriteAllText(AppPaths.LastExitFile,
                JsonSerializer.Serialize(payload) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Refresh the "last seen alive" time without changing the reason.</summary>
    public static void TouchRunning()
    {
        var marker = Read();
        if (marker is null || marker.Clean)
            return;
        Write(false, marker.Reason.Length > 0 ? marker.Reason : "running");
    }

    /// <summary>One plain-text line for the startup message and /last.</summary>
    public static string DescribePrevious(ExitMarker? marker, DateTimeOffset? bootStart = null)
    {
        if (marker is null)
            return "";
        var reason = (marker.Reason.Length > 0 ? marker.Reason : "unknown")
            .Replace('-', ' ');
        if (marker.Clean)
            return $"Last exit: clean ({reason}) at {Short(marker.At, true)}.";

        // A monitor that died seconds after this boot started is a restart, not
        // a power loss: the shutdown sequence never got a chance to run.
        if (StartedDuringThisBoot(marker, bootStart) && ShortLived(marker))
        {
            return "Last run stopped without a clean exit while UPSGuard was " +
                   "starting. The monitor was restarted - this is not a power loss.";
        }

        return "Last exit: NO CLEAN SHUTDOWN - power loss or crash. " +
               $"Running since {Short(marker.Started, true)}, " +
               $"last seen alive {Short(marker.At)}.";
    }

    private static bool StartedDuringThisBoot(ExitMarker marker, DateTimeOffset? bootStart)
    {
        if (marker.Started is not { } started)
            return false;
        var boot = bootStart ?? BootStartLocal();
        return boot is not null && started >= boot.Value.AddSeconds(-5);
    }

    private static bool ShortLived(ExitMarker marker)
    {
        if (marker.Started is not { } started || marker.At is not { } at)
            return false;
        return at >= started && at - started < TimeSpan.FromMinutes(3);
    }

    private static DateTimeOffset? BootStartLocal()
    {
        var boot = BootCoordinator.BootTime();
        return boot is null
            ? null
            : DateTimeOffset.FromUnixTimeMilliseconds((long)(boot.Value * 1000)).ToLocalTime();
    }

    public static TimeSpan? Age(ExitMarker? marker, DateTimeOffset? now = null)
    {
        if (marker?.Started is not { } started)
            return null;
        var age = (now ?? DateTimeOffset.Now) - started;
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }

    private static string Short(DateTimeOffset? value, bool withDate = false) =>
        value is null ? "unknown"
        : withDate ? value.Value.LocalDateTime.ToString("dd MMM HH:mm")
        : value.Value.LocalDateTime.ToString("HH:mm");

    private static DateTimeOffset? ParseTime(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String)
            return null;
        return DateTimeOffset.TryParse(value.GetString(), out var parsed) ? parsed : null;
    }
}
