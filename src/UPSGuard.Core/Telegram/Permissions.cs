using System.Text.Json;
using UPSGuard.Core.Config;

namespace UPSGuard.Core.Telegram;

/// <summary>Per-user rights for the Telegram bot. Only the owner may grant them.</summary>
public static class Permissions
{
    public static readonly IReadOnlyDictionary<string, string> Catalog =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["view"] = "status, plugs, last exit, menu and help",
            ["alert"] = "show the full-screen warning on the PC (/alert)",
            ["alarm"] = "silence the loud PC alarm, quiet hours (/dnd)",
            ["policy"] = "auto-shutdown timer, delay, pause and resume",
            ["power"] = "shut down, restart, sleep, hibernate, cancel",
            ["sessions"] = "list terminal and RDP sessions (/sessions)",
            ["remote"] = "disconnect RDP and repair stream helpers",
            ["audio"] = "switch the PC's playback device (/audio)",
            ["exec"] = "open /run shell sessions, read-only switch",
            ["names"] = "rename plugs (/name)",
        };

    public static readonly IReadOnlyDictionary<string, string> Commands =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = "view",
            ["plugs"] = "view",
            ["sensors"] = "view",
            ["last"] = "view",
            ["menu"] = "view",
            ["start"] = "view",
            ["whoami"] = "view",
            ["help"] = "view",
            ["alert"] = "alert",
            ["dnd"] = "alarm",
            ["timer"] = "policy",
            ["delay"] = "policy",
            ["pause"] = "policy",
            ["resume"] = "policy",
            ["shutdown"] = "power",
            ["restart"] = "power",
            ["sleep"] = "power",
            ["hibernate"] = "power",
            ["cancel"] = "power",
            ["sessions"] = "sessions",
            ["rdp"] = "remote",
            ["rdpfix"] = "remote",
            ["streamfix"] = "remote",
            ["audio"] = "audio",
            ["run"] = "exec",
            ["readonly"] = "exec",
            ["name"] = "names",
        };

    public static readonly IReadOnlyDictionary<string, string> Aliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = "view",
            ["read"] = "view",
            ["readonly"] = "exec",
            ["shell"] = "exec",
            ["alarms"] = "alarm",
            ["shutdown"] = "power",
            ["restart"] = "power",
            ["timer"] = "policy",
            ["delay"] = "policy",
            ["dnd"] = "alarm",
            ["rdp"] = "remote",
            ["streamfix"] = "remote",
            ["sound"] = "audio",
            ["speaker"] = "audio",
            ["speakers"] = "audio",
            ["rename"] = "names",
            ["names"] = "names",
        };

    public static readonly IReadOnlyDictionary<string, HashSet<string>> Presets =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["viewer"] = new() { "view" },
            ["operator"] = new() { "view", "alert", "alarm", "sessions", "remote", "audio" },
            ["poweruser"] = new()
            {
                "view", "alert", "alarm", "policy", "power", "sessions", "remote", "audio", "names",
            },
            ["all"] = new(Catalog.Keys, StringComparer.OrdinalIgnoreCase),
            ["everything"] = new(Catalog.Keys, StringComparer.OrdinalIgnoreCase),
        };

    public static HashSet<string> Normalise(JsonElement? value)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in Tokens(value))
        {
            if (Presets.TryGetValue(word, out var preset))
                result.UnionWith(preset);
            else if (Catalog.ContainsKey(word))
                result.Add(word);
            else if (Aliases.TryGetValue(word, out var right))
                result.Add(right);
        }
        return result;
    }

    public static IEnumerable<string> Tokens(JsonElement? value)
    {
        if (value is null)
            yield break;

        switch (value.Value.ValueKind)
        {
            case JsonValueKind.String:
                foreach (var part in value.Value.GetString()!
                             .Replace(',', ' ')
                             .Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    yield return part.ToLowerInvariant();
                break;
            case JsonValueKind.Array:
                foreach (var item in value.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        yield return item.GetString()!.Trim().ToLowerInvariant();
                    else if (item.ValueKind == JsonValueKind.Array)
                        foreach (var nested in Tokens(item))
                            yield return nested;
                }
                break;
        }
    }

    public static string Summary(IEnumerable<string> rights)
    {
        var chosen = rights.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = Catalog.Keys.Where(chosen.Contains).ToList();
        return names.Count > 0 ? string.Join(", ", names) : "no rights";
    }

    /// <summary>Rights for a Telegram user id, or null when they are not allowed at all.</summary>
    public static HashSet<string>? RightsFor(TelegramConfig telegram, long userId)
    {
        if (OwnerId(telegram) is long owner && owner == userId)
            return new HashSet<string>(Catalog.Keys, StringComparer.OrdinalIgnoreCase);

        if (telegram.Users.TryGetValue(userId.ToString(), out var entry))
            return Normalise(entry);

        foreach (var admin in telegram.Admins)
        {
            if (IdOf(admin) == userId)
                return new HashSet<string>(Catalog.Keys, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var allowed in telegram.AllowedUsers)
        {
            if (IdOf(allowed) == userId)
                return new HashSet<string>(new[] { "view" }, StringComparer.OrdinalIgnoreCase);
        }

        return null;
    }

    public static long? OwnerId(TelegramConfig telegram)
    {
        var raw = telegram.OwnerId;
        if (string.IsNullOrWhiteSpace(raw))
            raw = telegram.ChatId;
        return long.TryParse(raw.Trim(), out var id) ? id : null;
    }

    private static long? IdOf(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var id) => id,
            JsonValueKind.String when long.TryParse(element.GetString(), out var id) => id,
            JsonValueKind.Object when element.TryGetProperty("id", out var prop) =>
                prop.ValueKind == JsonValueKind.Number ? prop.GetInt64() :
                long.TryParse(prop.ToString(), out var parsed) ? parsed : null,
            _ => null,
        };
}
