using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UPSGuard.Core.Boot;
using UPSGuard.Core.Config;
using UPSGuard.Core.Probe;

namespace UPSGuard.Core.Diagnostics;

/// <summary>
/// Builds a small ZIP that a user can attach to a bug report: a summary, the
/// config with every secret masked, the tail of the log and a fresh sensor
/// probe. It never contains the bot token, exec passwords, webhook URL or
/// chat ids, so it can be shared in a public issue.
/// </summary>
public static class DiagnosticsBundle
{
    private const int LogTailLines = 400;

    private static readonly string[] SecretFragments =
    {
        "password", "token", "secret", "apikey", "api_key", "authorization",
    };

    private static readonly string[] MaskedProperties =
    {
        "url", "topic", "server",
    };

    private static readonly string[] IdProperties =
    {
        "chat_id", "owner_id", "username", "from", "to",
    };

    private static readonly Regex MacPattern = new(
        @"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static async Task<string> CreateAsync(
        AppConfig config,
        Log log,
        string? targetPath = null,
        CancellationToken token = default)
    {
        AppPaths.EnsureDirs();
        targetPath = NormaliseTarget(targetPath);
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var work = Path.Combine(Path.GetTempPath(),
            $"upsguard-diagnostics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var logs = Path.Combine(work, "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(work, "summary.txt"),
                RedactText(await BuildSummaryAsync(config, log, token).ConfigureAwait(false)),
                Encoding.UTF8);

            File.WriteAllText(Path.Combine(work, "config.redacted.json"),
                RedactConfig(ReadConfig(config)), Encoding.UTF8);

            CopyTail(log.FilePath, Path.Combine(logs, "upsguard.log"), LogTailLines);
            CopyIfExists(AppPaths.StateFile, Path.Combine(work, "state.json"));
            CopyIfExists(AppPaths.LastExitFile, Path.Combine(work, "last-exit.json"));
            CopyIfExists(AppPaths.HeadlessFile, Path.Combine(work, "boot-monitor.json"));
            CopyIfExists(AppPaths.UiFile, Path.Combine(work, "tray-app.json"));
            CopyIfExists(AppPaths.VersionFile, Path.Combine(work, "last-version.txt"));

            if (File.Exists(targetPath))
                File.Delete(targetPath);
            ZipFile.CreateFromDirectory(work, targetPath, CompressionLevel.Optimal, false);
            return targetPath;
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public static string DefaultFileName() =>
        $"UPSGuard-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip";

    public static string DefaultFolder()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
            return desktop;
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents) && Directory.Exists(documents))
            return documents;
        return AppPaths.DataDir;
    }

    /// <summary>
    /// Mask every credential in a config JSON document. Kept public so the test
    /// suite can assert that no secret can slip into a shared archive.
    /// </summary>
    public static string RedactConfig(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return "{\n  \"error\": \"config.json could not be parsed\"\n}";
        }
        if (node is null)
            return "{}";
        Mask(node, null);
        return node.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static void Mask(JsonNode node, string? propertyName)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj.ToList())
                {
                    var name = pair.Key;
                    var lower = name.ToLowerInvariant();
                    if (pair.Value is null)
                        continue;

                    if (SecretFragments.Any(fragment => lower.Contains(fragment, StringComparison.Ordinal)))
                    {
                        obj[name] = "***redacted***";
                        continue;
                    }
                    if (MaskedProperties.Contains(lower))
                    {
                        if (pair.Value.GetValueKind() == JsonValueKind.String &&
                            pair.Value.GetValue<string>().Length > 0)
                            obj[name] = "***redacted***";
                        continue;
                    }
                    if (IdProperties.Contains(lower))
                    {
                        if (pair.Value.GetValueKind() == JsonValueKind.String)
                            obj[name] = MaskId(pair.Value.GetValue<string>());
                        continue;
                    }
                    if (lower == "mac")
                    {
                        if (pair.Value.GetValueKind() == JsonValueKind.String)
                            obj[name] = MaskMac(pair.Value.GetValue<string>());
                        continue;
                    }
                    if (lower is "macs" or "labels" && pair.Value is JsonObject map)
                    {
                        MaskMapKeys(map, maskValues: lower == "macs");
                        continue;
                    }
                    if (lower is "allowed_users" or "admins" or "users" or "names" &&
                        pair.Value is JsonObject people)
                    {
                        MaskMapKeys(people, maskValues: false);
                        continue;
                    }
                    Mask(pair.Value, name);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    if (child is not null)
                        Mask(child, propertyName);
                }
                break;
        }
    }

    private static void MaskMapKeys(JsonObject map, bool maskValues)
    {
        foreach (var pair in map.ToList())
        {
            var isMac = ProbeClient.NormaliseMac(pair.Key) is not null;
            var key = isMac ? MaskMac(pair.Key) : MaskId(pair.Key);
            var value = pair.Value;
            if (maskValues && value?.GetValueKind() == JsonValueKind.String)
                value = JsonValue.Create(MaskMac(value.GetValue<string>()));
            map.Remove(pair.Key);
            map[key] = value?.DeepClone();
        }
    }

    private static string MaskId(string value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
            return "";
        if (text.Contains('@', StringComparison.Ordinal))
        {
            var at = text.IndexOf('@');
            var local = text[..at];
            var domain = text[at..];
            var keep = local.Length <= 1 ? "*" : local[..1];
            return $"{keep}***{domain}";
        }
        return text.Length <= 4 ? "***" : $"***{text[^4..]}";
    }

    private static string MaskMac(string value)
    {
        var normalised = ProbeClient.NormaliseMac(value);
        if (normalised is null)
            return "***";
        var parts = normalised.Split(':');
        return $"**:**:**:**:**:{parts[^1]}";
    }

    /// <summary>
    /// Mask any MAC address that reached a free-text line (probe summary, log
    /// tail). The config redactor works on property names; this catches values
    /// embedded in prose.
    /// </summary>
    public static string RedactText(string text) =>
        MacPattern.Replace(text, match => MaskMac(match.Value));

    private static string ReadConfig(AppConfig config)
    {
        try
        {
            if (File.Exists(AppPaths.ConfigFile))
                return File.ReadAllText(AppPaths.ConfigFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return JsonSerializer.Serialize(config, ConfigStore.JsonOptions);
    }

    private static async Task<string> BuildSummaryAsync(
        AppConfig config, Log log, CancellationToken token)
    {
        var text = new StringBuilder();
        text.AppendLine("UPSGuard diagnostics");
        text.AppendLine("===================");
        text.AppendLine($"Generated:      {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        text.AppendLine($"Version:        {AppPaths.AppVersion}");
        text.AppendLine($"Host:           {Environment.MachineName}");
        text.AppendLine($"User:           {Environment.UserName}");
        text.AppendLine($"Elevated:       {BootInstaller.IsElevated()}");
        text.AppendLine($"OS:             {RuntimeInformation.OSDescription}");
        text.AppendLine($"Runtime:        {RuntimeInformation.FrameworkDescription}");
        text.AppendLine($"Process arch:   {RuntimeInformation.ProcessArchitecture}");
        text.AppendLine($"Exe:            {Environment.ProcessPath}");
        text.AppendLine($"Data folder:    {AppPaths.DataDir}");
        text.AppendLine($"Config file:    {AppPaths.ConfigFile}");
        text.AppendLine($"Time zone:      {TimeZoneInfo.Local.Id}");
        text.AppendLine($"Culture:        {System.Globalization.CultureInfo.CurrentCulture.Name}");
        text.AppendLine();

        text.AppendLine("Setup");
        text.AppendLine("-----");
        text.AppendLine($"Start with Windows:   {Autostart.IsEnabled()}");
        text.AppendLine($"Boot task:            {ScheduledTasks.BootTaskExists()}");
        text.AppendLine($"Watchdog task:        {ScheduledTasks.WatchdogTaskExists()}");
        text.AppendLine($"Monitoring paused:     {File.Exists(AppPaths.PausedFile)}");
        text.AppendLine($"Shutdown timer off:   {File.Exists(AppPaths.TimerOffFile)}");
        text.AppendLine($"Dry run:              {config.DryRun}");
        text.AppendLine($"Poll every:           {config.Detection.PollIntervalSeconds:0.#} s");
        text.AppendLine($"Failures required:    {config.Detection.FailureThreshold}");
        text.AppendLine($"Shutdown mode:        {config.Shutdown.Mode}");
        text.AppendLine($"Shutdown delay:       {config.Shutdown.DelaySeconds:0} s");
        text.AppendLine($"Telegram configured:  {config.Notify.Channels.Telegram.IsConfigured}");
        text.AppendLine();

        text.AppendLine("Sensors");
        text.AppendLine("-------");
        var hosts = config.Plug.AllHosts();
        if (hosts.Count == 0)
        {
            text.AppendLine("No sensor address is configured.");
        }
        else
        {
            try
            {
                var probe = new ProbeClient();
                var group = await probe.ProbeGroupAsync(
                    hosts, config.Plug.Ports, config.Plug.TimeoutSeconds,
                    config.Plug.PingEnabled, config.Plug.Macs, config.Plug.Mac,
                    config.Plug.Labels, detailed: true, token: token).ConfigureAwait(false);
                foreach (var result in group.Results)
                {
                    text.AppendLine(
                        $"{group.NameFor(result)} ({result.Host}): {result.Describe()} " +
                        $"[{result.ElapsedMs} ms]");
                }
                text.AppendLine(group.Reachable
                    ? "Result: at least one sensor answered (mains power looks OK)."
                    : "Result: every sensor is unreachable (outage signal).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                text.AppendLine($"Probe failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        text.AppendLine();

        text.AppendLine("Data folder contents");
        text.AppendLine("--------------------");
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppPaths.DataDir, "*",
                         SearchOption.AllDirectories).Take(80))
            {
                var info = new FileInfo(file);
                var relative = Path.GetRelativePath(AppPaths.DataDir, file);
                text.AppendLine($"{relative}  ({info.Length} bytes)");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            text.AppendLine($"Could not list files: {ex.Message}");
        }
        text.AppendLine();

        var recent = log.Tail();
        text.AppendLine($"Log tail ({Math.Min(recent.Count, 50)} of {recent.Count} lines)");
        text.AppendLine("--------------------------------------------------------------");
        foreach (var line in recent.TakeLast(50))
            text.AppendLine(line);

        return text.ToString();
    }

    private static string NormaliseTarget(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return Path.Combine(DefaultFolder(), DefaultFileName());

        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(targetPath));
        if (Directory.Exists(full) || full.EndsWith(Path.DirectorySeparatorChar) ||
            full.EndsWith(Path.AltDirectorySeparatorChar))
            return Path.Combine(full, DefaultFileName());
        if (!Path.HasExtension(full))
            return Path.Combine(full, DefaultFileName());
        return full;
    }

    private static void CopyTail(string source, string destination, int lines)
    {
        try
        {
            if (!File.Exists(source))
                return;
            using var stream = new FileStream(source, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var tail = new Queue<string>(lines);
            while (reader.ReadLine() is { } line)
            {
                tail.Enqueue(line);
                while (tail.Count > lines)
                    tail.Dequeue();
            }
            File.WriteAllLines(destination, tail.Select(RedactText), Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void CopyIfExists(string source, string destination)
    {
        try
        {
            if (!File.Exists(source))
                return;
            File.Copy(source, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
