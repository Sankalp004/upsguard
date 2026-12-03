using System.Net.Http.Json;
using UPSGuard.Core;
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

/// <summary>A row of inline buttons: (label, callback data).</summary>
public sealed record TgButton(string Text, string Data);

/// <summary>
/// Minimal Telegram Bot API client: sendMessage for alerts and replies,
/// getUpdates for commands and button presses. One HttpClient for the process
/// lifetime.
/// </summary>
public sealed class TelegramClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _apiBase;

    public TelegramClient(string botToken, HttpClient? http = null)
    {
        _apiBase = $"https://api.telegram.org/bot{botToken.Trim()}/";
        _http = http ?? HttpFactory.Create(TimeSpan.FromSeconds(60));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"UPSGuard/{AppPaths.AppVersion}");
    }

    public Task<bool> SendMessageAsync(
        string chatId,
        string text,
        CancellationToken token = default) =>
        SendMessageAsync(chatId, text, null, null, false, token);

    public async Task<bool> SendMessageAsync(
        string chatId,
        string text,
        string? parseMode,
        IReadOnlyList<IReadOnlyList<TgButton>>? buttons = null,
        bool silent = false,
        CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["chat_id"] = chatId,
            ["text"] = text,
            ["disable_web_page_preview"] = true,
            ["disable_notification"] = silent,
        };
        if (!string.IsNullOrEmpty(parseMode))
            payload["parse_mode"] = parseMode;
        if (buttons is { Count: > 0 })
        {
            payload["reply_markup"] = new Dictionary<string, object>
            {
                ["inline_keyboard"] = buttons
                    .Select(row => row
                        .Select(button => new Dictionary<string, string>
                        {
                            ["text"] = button.Text,
                            ["callback_data"] = button.Data,
                        })
                        .ToArray())
                    .ToArray(),
            };
        }

        using var response = await _http
            .PostAsJsonAsync(_apiBase + "sendMessage", payload, token)
            .ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public async Task<long?> SendMessageReturningIdAsync(
        string chatId,
        string text,
        string? parseMode = null,
        IReadOnlyList<IReadOnlyList<TgButton>>? buttons = null,
        CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["chat_id"] = chatId,
            ["text"] = text,
            ["disable_web_page_preview"] = true,
            ["disable_notification"] = false,
        };
        if (!string.IsNullOrEmpty(parseMode))
            payload["parse_mode"] = parseMode;
        if (buttons is { Count: > 0 })
        {
            payload["reply_markup"] = new Dictionary<string, object>
            {
                ["inline_keyboard"] = buttons
                    .Select(row => row
                        .Select(button => new Dictionary<string, string>
                        {
                            ["text"] = button.Text,
                            ["callback_data"] = button.Data,
                        })
                        .ToArray())
                    .ToArray(),
            };
        }

        try
        {
            using var response = await _http
                .PostAsJsonAsync(_apiBase + "sendMessage", payload, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            using var body = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            return body.RootElement.TryGetProperty("result", out var result) &&
                   result.TryGetProperty("message_id", out var id)
                ? id.GetInt64()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public async Task<bool> EditMessageAsync(
        string chatId,
        long messageId,
        string text,
        IReadOnlyList<IReadOnlyList<TgButton>>? buttons,
        CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["text"] = text,
            ["parse_mode"] = "HTML",
            ["disable_web_page_preview"] = true,
            ["reply_markup"] = new Dictionary<string, object>
            {
                ["inline_keyboard"] = (buttons ?? Array.Empty<IReadOnlyList<TgButton>>())
                    .Select(row => row
                        .Select(button => new Dictionary<string, string>
                        {
                            ["text"] = button.Text,
                            ["callback_data"] = button.Data,
                        })
                        .ToArray())
                    .ToArray(),
            },
        };

        try
        {
            using var response = await _http
                .PostAsJsonAsync(_apiBase + "editMessageText", payload, token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return true;
            // Telegram reports "message is not modified" when a Refresh tap
            // produced identical content. That is still a successful update.
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return body.Contains("message is not modified", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task SetMyCommandsAsync(
        IEnumerable<(string Command, string Description)> commands,
        CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["commands"] = commands
                .Select(pair => new Dictionary<string, string>
                {
                    ["command"] = pair.Command,
                    ["description"] = pair.Description,
                })
                .ToArray(),
        };
        try
        {
            using var response = await _http
                .PostAsJsonAsync(_apiBase + "setMyCommands", payload, token)
                .ConfigureAwait(false);
            using var menu = await _http
                .PostAsJsonAsync(_apiBase + "setChatMenuButton",
                    new Dictionary<string, object>
                    {
                        ["menu_button"] = new Dictionary<string, string> { ["type"] = "commands" },
                    }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
        }
    }

    public async Task AnswerCallbackAsync(
        string callbackId,
        string text = "",
        CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["callback_query_id"] = callbackId,
            ["text"] = text,
        };
        try
        {
            using var response = await _http
                .PostAsJsonAsync(_apiBase + "answerCallbackQuery", payload, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
        }
    }

    public async Task<bool> DeleteMessageAsync(
        string chatId, long messageId, CancellationToken token = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
        };
        try
        {
            using var response = await _http
                .PostAsJsonAsync(_apiBase + "deleteMessage", payload, token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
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

    /// <summary>
    /// Ask Telegram for a user's display name so the settings list can show
    /// something friendlier than a numeric id. Returns null when the account
    /// has never messaged the bot.
    /// </summary>
    public async Task<string?> GetChatNameAsync(string userId, CancellationToken token = default)
    {
        var payload = new Dictionary<string, object> { ["chat_id"] = userId.Trim() };
        try
        {
            using var response = await _http
                .PostAsJsonAsync(_apiBase + "getChat", payload, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            using var body = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (!body.RootElement.TryGetProperty("result", out var result))
                return null;
            var parts = new[]
            {
                result.TryGetProperty("first_name", out var first) ? first.GetString() : null,
                result.TryGetProperty("last_name", out var last) ? last.GetString() : null,
            };
            var name = string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
            if (name.Length > 0)
                return name;
            if (result.TryGetProperty("username", out var username))
                return username.GetString();
            return result.TryGetProperty("title", out var title) ? title.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class TgUpdatesResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("result")] public List<TgUpdate>? Result { get; set; }
    }
}
