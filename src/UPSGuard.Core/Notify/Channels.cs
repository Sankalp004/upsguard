using System.Net;
using System.Text;
using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Telegram;

namespace UPSGuard.Core.Notify;

/// <summary>A remote alert. Titles and messages are plain text: markup tags are stripped.</summary>
public sealed record Alert
{
    private static readonly string[] Tags =
    {
        "<b>", "</b>", "<i>", "</i>", "<u>", "</u>", "<s>", "</s>",
        "<code>", "</code>", "<pre>", "</pre>",
    };

    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public string Severity { get; init; } = "warning";
    public string Event { get; init; } = "outage";
    public bool AllowCancel { get; init; }

    public Alert() { }

    public Alert(string title, string message, string severity = "warning",
        string @event = "outage", bool allowCancel = false)
    {
        Title = Strip(title);
        Message = Strip(message);
        Severity = severity;
        Event = @event;
        AllowCancel = allowCancel;
    }

    public string Text => $"{Title}\n{Message}";

    public static string Strip(string text)
    {
        foreach (var tag in Tags)
            text = text.Replace(tag, "", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    public static string EscapeHtml(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}

public interface INotifyChannel
{
    string Name { get; }
    bool Ready();
    Task<bool> SendAsync(Alert alert, TimeSpan? timeout = null, CancellationToken token = default);
}

internal static class NotifyHttp
{
    private static readonly HttpClient Client = HttpFactory.Create(TimeSpan.FromSeconds(30));

    public static async Task<(int Status, string Body)> PostJsonAsync(
        string url, object payload, TimeSpan timeout, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("User-Agent", "UPSGuard/1.0");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        using var response = await Client.SendAsync(request, cts.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return ((int)response.StatusCode, body);
    }
}

public sealed class TelegramChannel : INotifyChannel
{
    private readonly TelegramClient _client;
    private readonly TelegramConfig _config;

    public TelegramChannel(TelegramClient client, TelegramConfig config)
    {
        _client = client;
        _config = config;
    }

    public string Name => "telegram";

    public bool Ready() => _config.IsConfigured;

    public async Task<bool> SendAsync(
        Alert alert, TimeSpan? timeout = null, CancellationToken token = default)
    {
        var icon = alert.Severity switch
        {
            "critical" => "!!",
            "info" => "i",
            _ => "!",
        };
        var text = $"{icon} <b>{Alert.EscapeHtml(alert.Title)}</b>\n" +
                   Alert.EscapeHtml(alert.Message);

        IReadOnlyList<IReadOnlyList<TgButton>>? buttons = null;
        if (alert.AllowCancel && _config.AllowCancel)
            buttons = new[] { new[] { new TgButton("Cancel shutdown", "cancel") } };

        return await _client.SendMessageAsync(
            _config.ChatId, text, "HTML", buttons,
            silent: alert.Severity != "critical", token).ConfigureAwait(false);
    }
}

public sealed class NtfyChannel : INotifyChannel
{
    private readonly NtfyConfig _config;
    private readonly TimeSpan _defaultTimeout;

    public NtfyChannel(NtfyConfig config, TimeSpan defaultTimeout)
    {
        _config = config;
        _defaultTimeout = defaultTimeout;
    }

    public string Name => "ntfy";

    public bool Ready() => _config.Topic.Trim().Length > 0;

    public async Task<bool> SendAsync(
        Alert alert, TimeSpan? timeout = null, CancellationToken token = default)
    {
        var server = (_config.Server.Length > 0 ? _config.Server : "https://ntfy.sh").TrimEnd('/');
        var payload = new Dictionary<string, object>
        {
            ["topic"] = _config.Topic,
            ["title"] = alert.Title,
            ["message"] = alert.Message,
            ["priority"] = _config.Priority,
            ["tags"] = alert.Event switch
            {
                "outage" => new[] { "electric_plug" },
                "warning" => new[] { "warning" },
                _ => new[] { "white_check_mark" },
            },
        };
        var (status, _) = await NotifyHttp.PostJsonAsync(
            server, payload, timeout ?? _defaultTimeout, token).ConfigureAwait(false);
        return status is >= 200 and < 300;
    }
}

public sealed class WebhookChannel : INotifyChannel
{
    private readonly WebhookConfig _config;
    private readonly TimeSpan _defaultTimeout;

    public WebhookChannel(WebhookConfig config, TimeSpan defaultTimeout)
    {
        _config = config;
        _defaultTimeout = defaultTimeout;
    }

    public string Name => "webhook";

    public bool Ready() => _config.Url.Trim().Length > 0;

    public async Task<bool> SendAsync(
        Alert alert, TimeSpan? timeout = null, CancellationToken token = default)
    {
        object payload;
        switch ((_config.Format ?? "discord").ToLowerInvariant())
        {
            case "discord":
                payload = new Dictionary<string, object>
                {
                    ["content"] = $"**{alert.Title}**\n{alert.Message}",
                    ["username"] = "UPSGuard",
                };
                break;
            case "slack":
                payload = new Dictionary<string, object>
                {
                    ["text"] = $"*{alert.Title}*\n{alert.Message}",
                };
                break;
            default:
                payload = new Dictionary<string, object>
                {
                    ["host"] = Environment.MachineName,
                    ["title"] = alert.Title,
                    ["message"] = alert.Message,
                    ["severity"] = alert.Severity,
                    ["event"] = alert.Event,
                    ["timestamp"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                };
                break;
        }

        var (status, _) = await NotifyHttp.PostJsonAsync(
            _config.Url, payload, timeout ?? _defaultTimeout, token).ConfigureAwait(false);
        return status is >= 200 and < 300;
    }
}

public sealed class EmailChannel : INotifyChannel
{
    private readonly EmailConfig _config;
    private readonly TimeSpan _defaultTimeout;

    public EmailChannel(EmailConfig config, TimeSpan defaultTimeout)
    {
        _config = config;
        _defaultTimeout = defaultTimeout;
    }

    public string Name => "email";

    public bool Ready() =>
        _config.Host.Trim().Length > 0 && _config.To.Trim().Length > 0;

    public async Task<bool> SendAsync(
        Alert alert, TimeSpan? timeout = null, CancellationToken token = default)
    {
        var budget = (timeout ?? _defaultTimeout) + TimeSpan.FromSeconds(7);
        var body = $"{alert.Message}\n\nHost: {Environment.MachineName}\nTime: {DateTime.Now}";
        await SmtpSender.SendAsync(
            _config.Host,
            _config.Port,
            _config.Ssl,
            _config.StartTls,
            _config.Username,
            _config.Password,
            _config.From.Length > 0 ? _config.From : _config.Username,
            _config.To,
            $"[UPSGuard] {alert.Title}",
            body,
            budget,
            token).ConfigureAwait(false);
        return true;
    }
}
