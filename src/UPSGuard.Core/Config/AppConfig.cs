using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace UPSGuard.Core.Config;

/// <summary>
/// The on-disk configuration. Property names map to the Python build's JSON
/// (snake_case) so an existing config.json keeps working unchanged.
/// </summary>
public sealed class AppConfig
{
    [JsonPropertyName("plug")] public PlugConfig Plug { get; set; } = new();
    [JsonPropertyName("detection")] public DetectionConfig Detection { get; set; } = new();
    [JsonPropertyName("shutdown")] public ShutdownConfig Shutdown { get; set; } = new();
    [JsonPropertyName("notify")] public NotifyConfig Notify { get; set; } = new();
    [JsonPropertyName("logging")] public LoggingConfig Logging { get; set; } = new();
    [JsonPropertyName("dry_run")] public bool DryRun { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class PlugConfig
{
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonPropertyName("extra_hosts")] public List<string> ExtraHosts { get; set; } = new();
    [JsonPropertyName("labels")] public Dictionary<string, string> Labels { get; set; } = new();
    [JsonPropertyName("macs")] public Dictionary<string, string> Macs { get; set; } = new();
    [JsonPropertyName("ports")] public List<int> Ports { get; set; } = new() { 80, 443 };
    [JsonPropertyName("mac")] public string? Mac { get; set; }
    [JsonPropertyName("track_by_mac")] public bool TrackByMac { get; set; } = true;
    [JsonPropertyName("ping_enabled")] public bool PingEnabled { get; set; } = true;
    [JsonPropertyName("timeout_seconds")] public double TimeoutSeconds { get; set; } = 1.5;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>Primary host first, then the extras, without duplicates.</summary>
    public IReadOnlyList<string> AllHosts()
    {
        var list = new List<string>();
        foreach (var host in new[] { Host }.Concat(ExtraHosts))
        {
            var trimmed = (host ?? "").Trim();
            if (trimmed.Length > 0 && !list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
        }
        return list;
    }
}

public sealed class DetectionConfig
{
    [JsonPropertyName("poll_interval_seconds")] public double PollIntervalSeconds { get; set; } = 10;
    [JsonPropertyName("failure_threshold")] public int FailureThreshold { get; set; } = 3;
    [JsonPropertyName("confirm_recheck_seconds")] public double ConfirmRecheckSeconds { get; set; } = 8;
    [JsonPropertyName("reference_hosts")] public List<string> ReferenceHosts { get; set; } = new();
    [JsonPropertyName("network_down_policy")] public string NetworkDownPolicy { get; set; } = "shutdown";
    [JsonPropertyName("lan_down_grace_seconds")] public double LanDownGraceSeconds { get; set; } = 120;
    [JsonPropertyName("cancel_snooze_seconds")] public double CancelSnoozeSeconds { get; set; } = 300;
    [JsonPropertyName("partial_alert_seconds")] public double PartialAlertSeconds { get; set; } = 600;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class ShutdownConfig
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "shutdown";
    [JsonPropertyName("delay_seconds")] public double DelaySeconds { get; set; } = 600;
    [JsonPropertyName("final_grace_seconds")] public double FinalGraceSeconds { get; set; } = 30;
    [JsonPropertyName("cancel_on_restore")] public bool CancelOnRestore { get; set; } = true;
    [JsonPropertyName("force")] public bool Force { get; set; }
    [JsonPropertyName("comment")] public string Comment { get; set; } =
        "Mains power lost - UPSGuard is shutting this PC down.";
    [JsonPropertyName("pre_shutdown_commands")] public List<string> PreShutdownCommands { get; set; } = new();

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class NotifyConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("beep_seconds")] public double BeepSeconds { get; set; } = 5;
    [JsonPropertyName("repeat_every_seconds")] public double RepeatEverySeconds { get; set; } = 180;
    [JsonPropertyName("desktop_overlay")] public bool DesktopOverlay { get; set; } = true;
    [JsonPropertyName("announce_startup")] public bool AnnounceStartup { get; set; } = true;
    [JsonPropertyName("announce_shutdown")] public bool AnnounceShutdown { get; set; } = true;
    [JsonPropertyName("announce_session_end")] public bool AnnounceSessionEnd { get; set; } = true;
    [JsonPropertyName("dnd")] public DndConfig Dnd { get; set; } = new();
    [JsonPropertyName("timeout_seconds")] public double TimeoutSeconds { get; set; } = 8;
    [JsonPropertyName("retries")] public int Retries { get; set; } = 3;
    [JsonPropertyName("readonly")] public bool ReadOnly { get; set; }
    [JsonPropertyName("channels")] public ChannelsConfig Channels { get; set; } = new();

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class DndConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("start")] public string Start { get; set; } = "22:00";
    [JsonPropertyName("end")] public string End { get; set; } = "07:00";
    [JsonPropertyName("days")] public List<int> Days { get; set; } = new();
    [JsonPropertyName("mode")] public string Mode { get; set; } = "silent";
    [JsonPropertyName("keep_critical")] public bool KeepCritical { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class ChannelsConfig
{
    [JsonPropertyName("telegram")] public TelegramConfig Telegram { get; set; } = new();
    [JsonPropertyName("ntfy")] public NtfyConfig Ntfy { get; set; } = new();
    [JsonPropertyName("webhook")] public WebhookConfig Webhook { get; set; } = new();
    [JsonPropertyName("email")] public EmailConfig Email { get; set; } = new();

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class TelegramConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("bot_token")] public string BotToken { get; set; } = "";
    [JsonPropertyName("chat_id")] public string ChatId { get; set; } = "";
    [JsonPropertyName("owner_id")] public string OwnerId { get; set; } = "";
    [JsonPropertyName("allow_cancel")] public bool AllowCancel { get; set; } = true;
    [JsonPropertyName("allowed_users")] public List<JsonElement> AllowedUsers { get; set; } = new();
    [JsonPropertyName("admins")] public List<JsonElement> Admins { get; set; } = new();
    [JsonPropertyName("users")] public Dictionary<string, JsonElement> Users { get; set; } = new();
    [JsonPropertyName("names")] public Dictionary<string, string> Names { get; set; } = new();
    [JsonPropertyName("exec_password")] public string ExecPassword { get; set; } = "";
    [JsonPropertyName("exec_admin_password")] public string ExecAdminPassword { get; set; } = "";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public bool IsConfigured =>
        Enabled && BotToken.Trim().Length > 0 && ChatId.Trim().Length > 0;
}

public sealed class NtfyConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("server")] public string Server { get; set; } = "https://ntfy.sh";
    [JsonPropertyName("topic")] public string Topic { get; set; } = "";
    [JsonPropertyName("priority")] public int Priority { get; set; } = 5;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class WebhookConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("format")] public string Format { get; set; } = "discord";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class EmailConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("host")] public string Host { get; set; } = "smtp.gmail.com";
    [JsonPropertyName("port")] public int Port { get; set; } = 587;
    [JsonPropertyName("starttls")] public bool StartTls { get; set; } = true;
    [JsonPropertyName("ssl")] public bool Ssl { get; set; }
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("password")] public string Password { get; set; } = "";
    [JsonPropertyName("from")] public string From { get; set; } = "";
    [JsonPropertyName("to")] public string To { get; set; } = "";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class LoggingConfig
{
    [JsonPropertyName("dir")] public string Dir { get; set; } = "logs";
    [JsonPropertyName("level")] public string Level { get; set; } = "INFO";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}
