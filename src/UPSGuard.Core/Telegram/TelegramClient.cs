using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UPSGuard.Core.Telegram;

public sealed class TgUser
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("is_bot")] public bool IsBot { get; set; }
    [JsonPropertyName("first_name")] public string FirstName { get; set; } = "";
    [JsonPropertyName("username")] public string? Username { get; set; }
}

public sealed class TgChat
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "private";
    [JsonPropertyName("title")] public string? Title { get; set; }
}

public sealed class TgMessage
{
    [JsonPropertyName("message_id")] public long MessageId { get; set; }
    [JsonPropertyName("from")] public TgUser? From { get; set; }
    [JsonPropertyName("chat")] public TgChat Chat { get; set; } = new();
    [JsonPropertyName("date")] public long Date { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
}

public sealed class TgCallbackQuery
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("from")] public TgUser? From { get; set; }
    [JsonPropertyName("data")] public string? Data { get; set; }
    [JsonPropertyName("message")] public TgMessage? Message { get; set; }
}

public sealed class TgUpdate
{
    [JsonPropertyName("update_id")] public long UpdateId { get; set; }
    [JsonPropertyName("message")] public TgMessage? Message { get; set; }
    [JsonPropertyName("callback_query")] public TgCallbackQuery? CallbackQuery { get; set; }
}

/// <summary>
/// Minimal Telegram Bot API client: sendMessage for alerts, getUpdates for
/// commands. One HttpClient for the process lifetime.
/// </summary>
public sealed class TelegramClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _apiBase;

    public TelegramClient(string botToken, HttpClient? http = null)
    {
        _apiBase = $"https://api.telegram.org/bot{botToken.Trim()}/";
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("UPSGuard/1.2.3");
    }

    public async Task<bool> SendMessageAsync(
        string chatId,
        string text,
        CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["chat_id"] = chatId,
            ["text"] = text,
            ["disable_web_page_preview"] = true,
        };
        using var response = await _http
            .PostAsJsonAsync(_apiBase + "sendMessage", payload, token)
            .ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<TgUpdate>> GetUpdatesAsync(
        long offset,
        int timeoutSeconds,
        CancellationToken token = default)
    {
        var url = $"{_apiBase}getUpdates?offset={offset}&timeout={timeoutSeconds}" +
                  "&allowed_updates=%5B%22message%22%2C%22callback_query%22%5D";
        using var response = await _http.GetAsync(url, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return Array.Empty<TgUpdate>();

        var body = await response.Content.ReadFromJsonAsync<TgUpdatesResponse>(token)
            .ConfigureAwait(false);
        return body?.Ok == true && body.Result is not null
            ? body.Result
            : Array.Empty<TgUpdate>();
    }

    public void Dispose() => _http.Dispose();

    private sealed class TgUpdatesResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("result")] public List<TgUpdate>? Result { get; set; }
    }
}
