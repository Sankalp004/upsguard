using System.Text.Json;
using System.Text.Json.Serialization;

namespace UPSGuard.Core.History;

public enum HistoryKind
{
    Started,
    Stopped,
    Outage,
    Restored,
    Partial,
    Cancelled,
    PowerAction,
}

public sealed record HistoryEntry
{
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; } = DateTimeOffset.Now;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    [JsonPropertyName("kind")] public HistoryKind Kind { get; init; }
    [JsonPropertyName("detail")] public string Detail { get; init; } = "";
    [JsonPropertyName("duration_seconds")] public double? DurationSeconds { get; init; }

    [JsonIgnore]
    public string Title => Kind switch
    {
        HistoryKind.Started => "Monitoring started",
        HistoryKind.Stopped => "Monitoring stopped",
        HistoryKind.Outage => "Power lost",
        HistoryKind.Restored => "Power restored",
        HistoryKind.Partial => "Partial outage",
        HistoryKind.Cancelled => "Alarm cancelled",
        HistoryKind.PowerAction => "Power action",
        _ => Kind.ToString(),
    };

    [JsonIgnore]
    public string DurationText => DurationSeconds is { } seconds && seconds > 0
        ? FormatDuration(TimeSpan.FromSeconds(seconds))
        : "";

    public static string FormatDuration(TimeSpan value)
    {
        if (value.TotalDays >= 1)
            return $"{(int)value.TotalDays}d {value.Hours}h {value.Minutes:00}m";
        if (value.TotalHours >= 1)
            return $"{(int)value.TotalHours}h {value.Minutes:00}m";
        if (value.TotalMinutes >= 1)
            return $"{(int)value.TotalMinutes}m {value.Seconds:00}s";
        return $"{Math.Max(0, (int)value.TotalSeconds)}s";
    }
}

/// <summary>Aggregates used by the tray, the settings window and Telegram.</summary>
public sealed record HistorySummary
{
    public int Outages { get; init; }
    public int PartialOutages { get; init; }
    public int Restores { get; init; }
    public int Cancels { get; init; }
    public TimeSpan TotalOutage { get; init; }
    public TimeSpan LongestOutage { get; init; }
    public DateTimeOffset? LastOutageAt { get; init; }
    public double? LastOutageSeconds { get; init; }
    public IReadOnlyList<HistoryEntry> Recent { get; init; } = Array.Empty<HistoryEntry>();

    public bool HasData => Outages > 0 || PartialOutages > 0 || Cancels > 0;

    public string LastOutageText => LastOutageAt is not { } at
        ? "never"
        : LastOutageSeconds is { } seconds
            ? $"{at.LocalDateTime:dd MMM HH:mm} ({HistoryEntry.FormatDuration(TimeSpan.FromSeconds(seconds))})"
            : $"{at.LocalDateTime:dd MMM HH:mm} (still active)";
}

/// <summary>
/// Append-only outage journal in %LOCALAPPDATA%\UPSGuard\runtime\history.jsonl.
/// Entries are small, survive restarts and are trimmed to the most recent
/// <c>maxEntries</c> lines so the file can never grow without bound.
/// </summary>
public sealed class OutageHistory
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly int _maxEntries;

    public OutageHistory(string? path = null, int maxEntries = 2000)
    {
        _path = path ?? AppPaths.HistoryFile;
        _maxEntries = Math.Max(20, maxEntries);
    }

    public string FilePath => _path;

    public HistoryEntry Record(
        HistoryKind kind, string detail = "", double? durationSeconds = null)
    {
        var entry = new HistoryEntry
        {
            At = DateTimeOffset.Now,
            Kind = kind,
            Detail = detail,
            DurationSeconds = durationSeconds,
        };
        try
        {
            lock (_gate)
            {
                AppPaths.EnsureDirs();
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                File.AppendAllText(_path, JsonSerializer.Serialize(entry) + Environment.NewLine);
                if (new FileInfo(_path).Length > 256 * 1024)
                    TrimLocked();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing a journal line must never stop the monitor.
        }
        return entry;
    }

    public IReadOnlyList<HistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(_path))
                return Array.Empty<HistoryEntry>();
            var entries = new List<HistoryEntry>();
            foreach (var line in ReadLines())
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<HistoryEntry>(line);
                    if (entry is not null)
                        entries.Add(entry);
                }
                catch (JsonException)
                {
                    // Skip a half-written line instead of losing the whole file.
                }
            }
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<HistoryEntry>();
        }
    }

    public HistorySummary Summary(int recent = 8)
    {
        var entries = Load();
        var outages = entries.Where(entry => entry.Kind == HistoryKind.Outage).ToList();
        var restores = entries.Where(entry => entry.Kind == HistoryKind.Restored).ToList();
        var durations = restores
            .Where(entry => entry.DurationSeconds is > 0)
            .Select(entry => TimeSpan.FromSeconds(entry.DurationSeconds!.Value))
            .ToList();

        var total = durations.Aggregate(TimeSpan.Zero, (sum, value) => sum + value);
        var ongoing = entries.Count > 0 && entries[^1].Kind == HistoryKind.Outage;
        if (ongoing)
        {
            var current = DateTimeOffset.Now - entries[^1].At;
            if (current > TimeSpan.Zero)
            {
                total += current;
                durations.Add(current);
            }
        }

        var lastOutage = outages.LastOrDefault();
        double? lastSeconds = lastOutage is null
            ? null
            : restores.LastOrDefault(entry => entry.At >= lastOutage.At)?.DurationSeconds;
        if (lastOutage is not null && lastSeconds is null && ongoing)
            lastSeconds = (DateTimeOffset.Now - lastOutage.At).TotalSeconds;

        return new HistorySummary
        {
            Outages = outages.Count,
            PartialOutages = entries.Count(entry => entry.Kind == HistoryKind.Partial),
            Restores = restores.Count,
            Cancels = entries.Count(entry => entry.Kind == HistoryKind.Cancelled),
            TotalOutage = total,
            LongestOutage = durations.Count == 0 ? TimeSpan.Zero : durations.Max(),
            LastOutageAt = lastOutage?.At,
            LastOutageSeconds = lastSeconds,
            Recent = entries.Count <= recent
                ? entries.AsEnumerable().Reverse().ToArray()
                : entries.Skip(entries.Count - recent).Reverse().ToArray(),
        };
    }

    public void Clear()
    {
        try
        {
            lock (_gate)
            {
                if (File.Exists(_path))
                    File.Delete(_path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void TrimLocked()
    {
        var lines = ReadLines().ToList();
        if (lines.Count <= _maxEntries)
            return;
        File.WriteAllLines(_path, lines.Skip(lines.Count - _maxEntries));
    }

    /// <summary>
    /// Read while the monitor may be appending. A plain File.ReadLines opens
    /// without sharing, so a burst of events could make the history screen look
    /// empty; this opens the file for shared read instead.
    /// </summary>
    private IEnumerable<string> ReadLines()
    {
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            yield return line;
    }
}
