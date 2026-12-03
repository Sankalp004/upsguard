using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UPSGuard.Core.Updates;

public enum UpdateState
{
    NotChecked,
    Checking,
    UpToDate,
    Available,
    Failed,
}

/// <summary>A published GitHub release as the update screen shows it.</summary>
public sealed record ReleaseInfo
{
    [JsonPropertyName("tag")] public string Tag { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("url")] public string Url { get; init; } = "";
    [JsonPropertyName("notes")] public string Notes { get; init; } = "";
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; init; }
    [JsonPropertyName("assets")] public IReadOnlyList<string> Assets { get; init; } = Array.Empty<string>();

    public string Version => Tag.TrimStart('v', 'V');
}

/// <summary>The cached outcome of the most recent update check.</summary>
public sealed record UpdateResult
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    [JsonPropertyName("state")] public UpdateState State { get; init; } = UpdateState.NotChecked;
    [JsonPropertyName("current")] public string CurrentVersion { get; init; } = AppPaths.AppVersion;
    [JsonPropertyName("release")] public ReleaseInfo? Release { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; } = "";
    [JsonPropertyName("checked_at")] public DateTimeOffset CheckedAt { get; init; }

    [JsonIgnore] public bool IsUpdateAvailable => State == UpdateState.Available;
    [JsonIgnore] public string LatestVersion => Release?.Version ?? "";

    /// <summary>One line for the settings window and the Telegram update screen.</summary>
    [JsonIgnore]
    public string StatusLine => State switch
    {
        UpdateState.Checking => "Checking the release page...",
        UpdateState.Available =>
            $"v{LatestVersion} is available - you have v{CurrentVersion}.",
        UpdateState.UpToDate =>
            $"You are on the latest version (v{CurrentVersion}).",
        UpdateState.Failed =>
            Message.Length > 0 ? Message : "The release page could not be reached.",
        _ => "Not checked yet.",
    };

    public static UpdateResult Failed(string message) => new()
    {
        State = UpdateState.Failed,
        Message = message,
        CheckedAt = DateTimeOffset.Now,
    };
}

/// <summary>
/// Compares dotted version tags. Accepts a leading "v", one to four numeric
/// components, and an optional prerelease suffix ("1.4.0-beta.2").
/// </summary>
public static class VersionCompare
{
    public static bool IsNewer(string? candidate, string? baseline) =>
        Compare(candidate, baseline) > 0;

    public static int Compare(string? left, string? right)
    {
        var (leftCore, leftPre) = Split(left);
        var (rightCore, rightPre) = Split(right);

        for (var i = 0; i < Math.Max(leftCore.Count, rightCore.Count); i++)
        {
            var a = i < leftCore.Count ? leftCore[i] : 0;
            var b = i < rightCore.Count ? rightCore[i] : 0;
            if (a != b)
                return a.CompareTo(b);
        }

        // 1.4.0 is newer than 1.4.0-beta; two prereleases compare lexically.
        if (leftPre.Length == 0 && rightPre.Length > 0)
            return 1;
        if (leftPre.Length > 0 && rightPre.Length == 0)
            return -1;
        return string.Compare(leftPre, rightPre, StringComparison.OrdinalIgnoreCase);
    }

    private static (List<int> Core, string Prerelease) Split(string? version)
    {
        var text = (version ?? "").Trim().TrimStart('v', 'V');
        var plus = text.IndexOf('+');
        if (plus >= 0)
            text = text[..plus];

        var dash = text.IndexOf('-');
        var prerelease = dash >= 0 ? text[(dash + 1)..] : "";
        if (dash >= 0)
            text = text[..dash];

        var core = new List<int>();
        foreach (var part in text.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            core.Add(int.TryParse(part, out var value) && value >= 0 ? value : 0);
        }
        if (core.Count == 0)
            core.Add(0);
        return (core, prerelease);
    }
}

/// <summary>
/// Reads the latest release from the project's GitHub repository. Nothing is
/// installed automatically: the UI only offers a link to the release page.
/// </summary>
public sealed class UpdateChecker
{
    public const string Repository = "Sankalp004/upsguard";
    public const string ReleasesUrl = "https://github.com/Sankalp004/upsguard/releases";
    public const string LatestApi = "https://api.github.com/repos/Sankalp004/upsguard/releases/latest";

    private static readonly HttpClient SharedHttp = CreateHttp();

    private readonly HttpClient _http;
    private readonly string _repository;

    public UpdateChecker(HttpClient? http = null, string? repository = null)
    {
        _http = http ?? SharedHttp;
        _repository = string.IsNullOrWhiteSpace(repository) ? Repository : repository.Trim();
    }

    public async Task<UpdateResult> CheckAsync(
        string currentVersion, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var url = $"https://api.github.com/repos/{_repository}/releases/latest";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"UPSGuard/{currentVersion}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Accept.ParseAdd("application/json");

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateResult
                {
                    State = UpdateState.UpToDate,
                    CurrentVersion = currentVersion,
                    Message = "No published release was found yet.",
                    CheckedAt = DateTimeOffset.Now,
                };
            }
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return UpdateResult.Failed(
                    "GitHub is rate-limiting the update check. Try again in a little while.");
            }
            if (!response.IsSuccessStatusCode)
            {
                return UpdateResult.Failed(
                    $"GitHub returned HTTP {(int)response.StatusCode} for the update check.");
            }

            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var release = ParseRelease(json);
            if (release is null)
                return UpdateResult.Failed("The release page returned an unexpected response.");

            var newer = VersionCompare.IsNewer(release.Version, currentVersion);
            return new UpdateResult
            {
                State = newer ? UpdateState.Available : UpdateState.UpToDate,
                CurrentVersion = currentVersion,
                Release = release,
                Message = newer
                    ? $"v{release.Version} is available."
                    : $"You are on the latest version (v{currentVersion}).",
                CheckedAt = DateTimeOffset.Now,
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return UpdateResult.Failed("The update check timed out. Check the PC's internet connection.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return UpdateResult.Failed($"Could not check for updates: {ex.Message}");
        }
    }

    /// <summary>Parse a GitHub "latest release" payload. Exposed for tests.</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
            return null;

        var tag = root.TryGetProperty("tag_name", out var tagElement)
            ? tagElement.GetString()?.Trim() ?? ""
            : "";
        if (tag.Length == 0)
            return null;

        var assets = new List<string>();
        if (root.TryGetProperty("assets", out var assetArray) &&
            assetArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetArray.EnumerateArray())
            {
                if (asset.TryGetProperty("name", out var name) &&
                    name.GetString() is { Length: > 0 } assetName)
                    assets.Add(assetName);
            }
        }

        DateTimeOffset? published = null;
        if (root.TryGetProperty("published_at", out var publishedElement) &&
            publishedElement.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(publishedElement.GetString(), out var parsed))
            published = parsed;

        var notes = root.TryGetProperty("body", out var body)
            ? body.GetString() ?? ""
            : "";
        if (notes.Length > 1500)
            notes = notes[..1500].TrimEnd() + "\n...";

        return new ReleaseInfo
        {
            Tag = tag,
            Name = root.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString()?.Trim() ?? tag
                : tag,
            Url = root.TryGetProperty("html_url", out var urlElement)
                ? urlElement.GetString()?.Trim() ?? ""
                : ReleasesUrl,
            Notes = notes.Trim(),
            PublishedAt = published,
            Assets = assets,
        };
    }

    // -- cached result ------------------------------------------------------- #

    public static UpdateResult? ReadCache(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var text = File.ReadAllText(path);
            return JsonSerializer.Deserialize<UpdateResult>(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void WriteCache(string path, UpdateResult result)
    {
        try
        {
            AppPaths.EnsureDirs();
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(result,
                new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        return client;
    }
}
