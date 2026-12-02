using System.Text.Json;
using UPSGuard.Core.Config;

namespace UPSGuard.Core.Lifecycle;

/// <summary>
/// Writes runtime/state.json with the same shape the Python build produced, so
/// `--status` and any external monitoring keep working.
/// </summary>
public static class StateStore
{
    public static void Write(
        string state,
        int failures,
        DateTimeOffset? deadline,
        DateTimeOffset startedAt,
        string host)
    {
        try
        {
            AppPaths.EnsureDirs();
            var payload = new Dictionary<string, object?>
            {
                ["state"] = state,
                ["failures"] = failures,
                ["deadline"] = deadline?.ToUnixTimeSeconds(),
                ["started_at"] = startedAt.ToUnixTimeSeconds(),
                ["host"] = host,
                ["updated_at"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            };
            File.WriteAllText(AppPaths.StateFile,
                JsonSerializer.Serialize(payload, ConfigStore.JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing a status snapshot must never stop the monitor.
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(AppPaths.StateFile))
                File.Delete(AppPaths.StateFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
