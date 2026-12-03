using System.Net;
using System.Text;
using System.Text.Json;
using UPSGuard.Core;
using UPSGuard.Core.Config;
using UPSGuard.Core.Telegram;

namespace UPSGuard.Tests;

public class ExecSecurityTests
{
    private sealed class FakeTelegramHandler : HttpMessageHandler
    {
        private readonly CancellationTokenSource _stop;
        private int _polls;
        public List<long> Deleted { get; } = new();
        public List<string> Sent { get; } = new();

        public FakeTelegramHandler(CancellationTokenSource stop) => _stop = stop;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var method = request.RequestUri!.AbsolutePath.Split('/').Last();
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var ok = "{\"ok\":true,\"result\":true}";

            switch (method)
            {
                case "getUpdates":
                {
                    _polls++;
                    if (_polls == 6)
                        _stop.Cancel();
                    var updates = _polls switch
                    {
                        3 => Update(1, 100, "/run"),
                        4 => Update(2, 101, "hunter2"),
                        5 => Update(3, 102, "whoami"),
                        _ => "[]",
                    };
                    return Json($"{{\"ok\":true,\"result\":{updates}}}");
                }
                case "sendMessage":
                {
                    Sent.Add(body);
                    return Json("{\"ok\":true,\"result\":{\"message_id\":300}}");
                }
                case "deleteMessage":
                {
                    using var parsed = JsonDocument.Parse(body);
                    Deleted.Add(parsed.RootElement.GetProperty("message_id").GetInt64());
                    return Json(ok);
                }
                default:
                    return Json(ok);
            }
        }

        private static string Update(long id, long messageId, string text) =>
            $"[{{\"update_id\":{id},\"message\":{{\"message_id\":{messageId}," +
            $"\"from\":{{\"id\":42,\"is_bot\":false,\"first_name\":\"Owner\"}}," +
            $"\"chat\":{{\"id\":42,\"type\":\"private\"}},\"date\":0,\"text\":\"{text}\"}}}}]";

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }

    [Fact]
    public async Task Exec_password_and_prompts_are_deleted_from_the_chat()
    {
        var stop = new CancellationTokenSource();
        var handler = new FakeTelegramHandler(stop);
        using var http = new HttpClient(handler);
        using var client = new TelegramClient("123:test", http);
        var telegram = new TelegramConfig
        {
            Enabled = true,
            OwnerId = "42",
            ChatId = "42",
            ExecPassword = "hunter2",
        };
        var host = new FakeBotHost();
        var log = new Log(Path.Combine(Path.GetTempPath(), "upsguard-exec-tests.log"));
        using var bot = new TelegramBot(client, telegram, host, log);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, timeout.Token);
        await bot.RunAsync(linked.Token);

        // The password message, the /run command and the bot's prompt must all
        // be gone; nothing that carries the password may be sent back.
        Assert.Contains(101, handler.Deleted);
        Assert.Contains(100, handler.Deleted);
        Assert.DoesNotContain(handler.Sent, text => text.Contains("hunter2"));
        Assert.Contains(handler.Sent, text => text.Contains("Exec session open"));
        Assert.Contains("exec:whoami", host.Calls);
    }
}
