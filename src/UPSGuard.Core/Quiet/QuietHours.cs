using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using UPSGuard.Core.Config;

namespace UPSGuard.Core.Quiet;

public enum AlarmAction
{
    Normal,
    Mute,
    Drop,
}

/// <summary>
/// Do-not-disturb for the PC's own alarm only. Telegram and the other remote
/// channels are never affected.
///
/// Two independent sources, in priority order:
///   1. runtime/quiet.json - a one-off mute that expires by itself;
///   2. notify.dnd in config.json - the recurring quiet-hours schedule.
/// </summary>
public static partial class QuietHours
{
    public const string ModeSilent = "silent";
    public const string ModeAll = "all";

    private static readonly string[] DayNames =
        { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

    private static readonly Dictionary<string, int> DayLookup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mon"] = 0, ["monday"] = 0,
        ["tue"] = 1, ["tues"] = 1, ["tuesday"] = 1,
        ["wed"] = 2, ["wednesday"] = 2,
        ["thu"] = 3, ["thur"] = 3, ["thurs"] = 3, ["thursday"] = 3,
        ["fri"] = 4, ["friday"] = 4,
        ["sat"] = 5, ["saturday"] = 5,
        ["sun"] = 6, ["sunday"] = 6,
    };

    [GeneratedRegex(@"^\s*(\d{1,2})\s*:\s*(\d{2})\s*$")]
    private static partial Regex ClockPattern();

    [GeneratedRegex(@"[, \s]+")]
    private static partial Regex DaySeparator();

    /// <summary>Minutes since midnight, or the fallback when the text is not HH:MM.</summary>
    public static int ParseHhmm(string? value, int fallback)
    {
        var match = ClockPattern().Match(value ?? "");
        if (!match.Success)
            return fallback;
        var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        if (hour is < 0 or > 23 || minute is < 0 or > 59)
            return fallback;
        return hour * 60 + minute;
    }

    public static string FormatHhmm(int minutes)
    {
        minutes = ((minutes % 1440) + 1440) % 1440;
        return $"{minutes / 60:00}:{minutes % 60:00}";
    }

    /// <summary>Weekday indexes, Monday = 0. An empty set means every day.</summary>
    public static HashSet<int> ParseDays(object? value)
    {
        var days = new HashSet<int>();
        if (value is null)
            return days;

        if (value is string text)
        {
            var trimmed = text.Trim().ToLowerInvariant();
            if (trimmed.Length == 0 || trimmed is "all" or "every" or "daily")
                return days;
            AddDayTokens(days, trimmed);
            return days;
        }

        if (value is IEnumerable<int> numbers)
        {
            foreach (var number in numbers)
            {
                if (number is >= 0 and <= 6)
                    days.Add(number);
            }
            return days;
        }

        if (value is System.Collections.IEnumerable list)
        {
            foreach (var item in list)
                AddDayTokens(days, Convert.ToString(item, CultureInfo.InvariantCulture) ?? "");
        }
        return days;
    }

    private static void AddDayTokens(HashSet<int> days, string text)
    {
        foreach (var token in DaySeparator().Split(text))
        {
            var part = token.Trim().ToLowerInvariant();
            if (part.Length == 0)
                continue;
            if (part.Length == 1 && part[0] is >= '0' and <= '6')
            {
                days.Add(part[0] - '0');
                continue;
            }
            if (DayLookup.TryGetValue(part, out var day))
                days.Add(day);
        }
    }

    /// <summary>True while the recurring quiet-hours window is active.</summary>
    public static bool InSchedule(DndConfig dnd, DateTime? now = null)
    {
        if (!dnd.Enabled)
            return false;

        var start = ParseHhmm(dnd.Start, 22 * 60);
        var end = ParseHhmm(dnd.End, 7 * 60);
        if (start == end)
            return false;

        var at = now ?? DateTime.Now;
        var minute = at.Hour * 60 + at.Minute;
        var days = ParseDays(dnd.Days);

        // Monday = 0 to match the Python build and the settings UI.
        var weekday = ((int)at.DayOfWeek + 6) % 7;

        if (start < end)
            return minute >= start && minute < end && (days.Count == 0 || days.Contains(weekday));

        if (minute >= start)
            return days.Count == 0 || days.Contains(weekday);
        if (minute < end)
        {
            var started = ((weekday - 1) % 7 + 7) % 7;
            return days.Count == 0 || days.Contains(started);
        }
        return false;
    }

    public static string ScheduleText(DndConfig dnd)
    {
        if (!dnd.Enabled)
            return "Quiet hours off";
        var days = ParseDays(dnd.Days);
        var when = days.Count == 0
            ? "every day"
            : string.Join(", ", days.OrderBy(day => day).Select(day => DayNames[day]));
        return $"Quiet hours {FormatHhmm(ParseHhmm(dnd.Start, 22 * 60))}-" +
               $"{FormatHhmm(ParseHhmm(dnd.End, 7 * 60))} ({when})";
    }

    public sealed record MuteState(string Mode, double Until);

    /// <summary>The active runtime mute, or null. Expired mutes delete themselves.</summary>
    public static MuteState? LoadMute(DateTimeOffset? now = null)
    {
        var path = AppPaths.QuietFile;
        if (!File.Exists(path))
            return null;
        try
        {
            var root = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var mode = root.TryGetProperty("mode", out var modeValue)
                ? (modeValue.GetString() ?? ModeSilent).Trim().ToLowerInvariant()
                : ModeSilent;
            if (mode is not (ModeSilent or ModeAll))
                mode = ModeSilent;

            var until = 0.0;
            if (root.TryGetProperty("until", out var untilValue))
            {
                if (untilValue.ValueKind == JsonValueKind.Number)
                    until = untilValue.GetDouble();
                else if (untilValue.ValueKind == JsonValueKind.String &&
                         double.TryParse(untilValue.GetString(), NumberStyles.Float,
                             CultureInfo.InvariantCulture, out var parsed))
                    until = parsed;
            }

            var stamp = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds() / 1000.0;
            if (until != 0 && until <= stamp)
            {
                Clear();
                return null;
            }
            return new MuteState(mode, until);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Silence the alarm; minutes of 0 or less means until cleared by hand.</summary>
    public static double Mute(double minutes = 0, string mode = ModeSilent)
    {
        if (mode is not (ModeSilent or ModeAll))
            mode = ModeSilent;
        var until = minutes > 0
            ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + minutes * 60
            : 0.0;

        AppPaths.EnsureDirs();
        var payload = new Dictionary<string, object>
        {
            ["mode"] = mode,
            ["until"] = until,
            ["set_at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        };
        File.WriteAllText(AppPaths.QuietFile,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return until;
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(AppPaths.QuietFile))
                File.Delete(AppPaths.QuietFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static bool Muted(DateTimeOffset? now = null) => LoadMute(now) is not null;

    public static string MuteText(DateTimeOffset? now = null)
    {
        var state = LoadMute(now);
        if (state is null)
            return "Alarm is on";

        var what = state.Mode == ModeAll ? "silenced completely" : "silent";
        if (state.Until == 0)
            return $"Alarm is {what} until you turn it back on";
        var until = DateTimeOffset.FromUnixTimeMilliseconds((long)(state.Until * 1000)).LocalDateTime;
        return $"Alarm is {what} until {until:HH:mm}";
    }

    /// <summary>The active quiet mode, or null when the alarm is normal.</summary>
    public static string? ActiveMode(DndConfig dnd, DateTime? now = null)
    {
        var mute = LoadMute();
        if (mute is not null)
            return mute.Mode;
        if (InSchedule(dnd, now))
            return dnd.Mode is ModeAll ? ModeAll : ModeSilent;
        return null;
    }

    public static AlarmAction ActionFor(DndConfig dnd, bool critical = false, DateTime? now = null)
    {
        var mode = ActiveMode(dnd, now);
        if (mode is null)
            return AlarmAction.Normal;
        if (mode == ModeSilent)
            return critical && dnd.KeepCritical ? AlarmAction.Normal : AlarmAction.Mute;
        // mode == all
        if (!dnd.KeepCritical)
            return AlarmAction.Drop;
        return critical ? AlarmAction.Mute : AlarmAction.Drop;
    }

    public static string StatusText(DndConfig dnd, DateTime? now = null)
    {
        var lines = new List<string>
        {
            ScheduleText(dnd),
            MuteText(),
        };
        var mode = ActiveMode(dnd, now);
        if (mode == ModeSilent)
            lines.Add("Right now: silent - no beep, the toast still appears.");
        else if (mode == ModeAll)
            lines.Add("Right now: completely quiet - no beep and no toast.");
        return string.Join("\n", lines);
    }
}
