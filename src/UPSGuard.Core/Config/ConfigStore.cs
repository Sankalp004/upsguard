using System.Text.Json;
using UPSGuard.Core.Probe;

namespace UPSGuard.Core.Config;

/// <summary>Loads and saves config.json, keeping unknown keys intact.</summary>
public static class ConfigStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppConfig Load(string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        if (!File.Exists(path))
        {
            var seeded = SeedDefault(path);
            try
            {
                // Write it out so the user has something to edit.
                Save(seeded, path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            return seeded;
        }
        var text = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<AppConfig>(text, JsonOptions)
                     ?? SeedDefault(path);
        Normalise(config);
        return config;
    }

    /// <summary>Write via temp file + replace so a crash cannot truncate config.</summary>
    public static void Save(AppConfig config, string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    private static AppConfig SeedDefault(string path)
    {
        var bundled = Path.Combine(AppPaths.InstallDir, "config.json");
        if (File.Exists(bundled))
        {
            try
            {
                var text = File.ReadAllText(bundled);
                var seeded = JsonSerializer.Deserialize<AppConfig>(text, JsonOptions);
                if (seeded is not null)
                {
                    Normalise(seeded);
                    return seeded;
                }
            }
            catch (JsonException)
            {
                // Fall through to built-in defaults; better to start than to die.
            }
        }
        var config = new AppConfig();
        Normalise(config);
        return config;
    }

    public static void Normalise(AppConfig config)
    {
        config.Plug.ExtraHosts ??= new List<string>();
        config.Plug.Labels ??= new Dictionary<string, string>();
        config.Plug.Macs ??= new Dictionary<string, string>();
        config.Plug.Host = (config.Plug.Host ?? "").Trim();
        config.Plug.ExtraHosts = config.Plug.ExtraHosts
            .Select(h => (h ?? "").Trim())
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (config.Plug.Ports.Count == 0)
            config.Plug.Ports = new List<int> { 80, 443 };
        config.Plug.Mac = ProbeClient.NormaliseMac(config.Plug.Mac);
        config.Plug.Macs = config.Plug.Macs
            .Where(pair => pair.Key.Trim().Length > 0)
            .Select(pair => (Host: pair.Key.Trim(), Mac: ProbeClient.NormaliseMac(pair.Value)))
            .Where(pair => pair.Mac is not null)
            .GroupBy(pair => pair.Host, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Mac!);
        config.Plug.TimeoutSeconds = Math.Clamp(config.Plug.TimeoutSeconds, 0.2, 30);

        config.Detection.PollIntervalSeconds =
            Math.Clamp(config.Detection.PollIntervalSeconds, 2, 3600);
        config.Detection.FailureThreshold = Math.Max(1, config.Detection.FailureThreshold);
        config.Detection.ConfirmRecheckSeconds =
            Math.Max(0, config.Detection.ConfirmRecheckSeconds);

        config.Shutdown.Mode = (config.Shutdown.Mode ?? "shutdown").Trim().ToLowerInvariant();
        if (config.Shutdown.Mode is not ("shutdown" or "restart" or "sleep" or "hibernate" or "none"))
            config.Shutdown.Mode = "shutdown";
        config.Shutdown.DelaySeconds = Math.Max(0, config.Shutdown.DelaySeconds);
    }

    public static AppConfig? ReloadIfChanged(AppConfig current, string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        if (!File.Exists(path))
            return null;
        try
        {
            var text = File.ReadAllText(path);
            var fresh = JsonSerializer.Deserialize<AppConfig>(text, JsonOptions);
            if (fresh is null)
                return null;
            Normalise(fresh);
            return JsonSerializer.Serialize(fresh, JsonOptions) ==
                   JsonSerializer.Serialize(current, JsonOptions)
                ? null
                : fresh;
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
