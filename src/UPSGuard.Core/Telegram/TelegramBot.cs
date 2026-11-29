using UPSGuard.Core.Detection;

namespace UPSGuard.Core.Telegram;

/// <summary>What the bot needs from the app; keeps the bot free of UI code.</summary>
public interface IBotHost
{
    string Version { get; }
    MonitorSnapshot Snapshot { get; }
    bool MonitoringPaused { get; }
    DateTimeOffset? ShutdownAt { get; }
    void RequestCancel(string reason);
    void RequestPause();
    void RequestResume();
}

/// <summary>
/// Long-polls Telegram for commands and answers them. Every command is checked
/// against the sender's rights; the owner may do anything.
/// </summary>
public sealed class TelegramBot : IDisposable
{
    private readonly TelegramClient _client;
    private readonly Config.TelegramConfig _telegram;
    private readonly IBotHost _host;
    private readonly Log _log;
    private long _offset;

    public TelegramBot(
        TelegramClient client,
        Config.TelegramConfig telegram,
        IBotHost host,
        Log log)
    {
        _client = client;
        _telegram = telegram;
        _host = host;
        _log = log;
    }

    public async Task RunAsync(CancellationToken token)
    {
        _log.Info("Telegram command loop started");
        await SkipBacklogAsync(token).ConfigureAwait(false);

        while (!token.IsCancellationRequested)
        {
            try
            {
                var updates = await _client.GetUpdatesAsync(_offset, 25, token).ConfigureAwait(false);
                foreach (var update in updates)
                {
                    _offset = Math.Max(_offset, update.UpdateId + 1);
                    await HandleAsync(update, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Error("Telegram poll failed", ex);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        _log.Info("Telegram command loop stopped");
    }

    /// <summary>Commands sent while the app was off should not fire on start.</summary>
    private async Task SkipBacklogAsync(CancellationToken token)
    {
        try
        {
            var recent = await _client.GetUpdatesAsync(-1, 0, token).ConfigureAwait(false);
            if (recent.Count > 0)
                _offset = recent.Max(u => u.UpdateId) + 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Could not read the Telegram backlog", ex);
        }
    }

    private async Task HandleAsync(TgUpdate update, CancellationToken token)
    {
        var message = update.Message;
        if (message?.Text is null || message.From is null || message.From.IsBot)
            return;

        var text = message.Text.Trim();
        if (!text.StartsWith('/'))
            return;

        var space = text.IndexOf(' ');
        var command = (space < 0 ? text[1..] : text[1..space]).ToLowerInvariant();
        var at = command.IndexOf('@');
        if (at >= 0)
            command = command[..at];

        var sender = message.From;
        var rights = Permissions.RightsFor(_telegram, sender.Id);
        if (rights is null)
        {
            _log.Warn($"Ignored /{command} from {sender.Id} ({sender.FirstName}): not authorised");
            await _client.SendMessageAsync(
                message.Chat.Id.ToString(),
                "This bot is private. Ask the owner of the PC for access.",
                token).ConfigureAwait(false);
            return;
        }

        if (!Permissions.Commands.TryGetValue(command, out var required))
        {
            await ReplyAsync(message.Chat.Id, $"Unknown command /{command}. Send /help.", token)
                .ConfigureAwait(false);
            return;
        }

        if (!rights.Contains(required))
        {
            var what = Permissions.Catalog.GetValueOrDefault(required, required);
            await ReplyAsync(message.Chat.Id,
                $"You do not have that right.\nIt needs {required} - {what}.",
                token).ConfigureAwait(false);
            return;
        }

        _log.Info($"/{command} from {sender.Id} ({sender.FirstName})");
        var reply = command switch
        {
            "status" => StatusText(),
            "plugs" => PlugsText(),
            "help" or "menu" => HelpText(rights),
            "cancel" => CancelText(),
            "pause" => PauseText(),
            "resume" => ResumeText(),
            _ => $"/{command} is not implemented in this build yet.",
        };
        await ReplyAsync(message.Chat.Id, reply, token).ConfigureAwait(false);
    }

    private Task ReplyAsync(long chatId, string text, CancellationToken token) =>
        _client.SendMessageAsync(chatId.ToString(), text, token);

    private string StatusText()
    {
        var snapshot = _host.Snapshot;
        var lines = new List<string>
        {
            $"UPSGuard {_host.Version}",
            $"State: {snapshot.State}",
        };
        if (snapshot.LastGroup is { } group)
        {
            lines.Add($"Devices: {group.Results.Count} checked in {group.ElapsedMs} ms");
            foreach (var result in group.Results)
                lines.Add($"- {group.NameFor(result)} ({result.Host}): {result.Describe()}");
        }
        if (snapshot.LastPollUtc != default)
            lines.Add($"Last check: {snapshot.LastPollUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (_host.MonitoringPaused)
            lines.Add("Monitoring: PAUSED");
        if (_host.ShutdownAt is { } at)
            lines.Add($"Shutdown at: {at.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        return string.Join("\n", lines);
    }

    private string PlugsText()
    {
        var group = _host.Snapshot.LastGroup;
        if (group is null)
            return "No probe has run yet.";
        return string.Join("\n", group.Results.Select(r =>
            $"{group.NameFor(r)} ({r.Host}): {(r.Reachable ? "UP" : "DOWN")}"));
    }

    private string HelpText(HashSet<string> rights)
    {
        var available = Permissions.Commands
            .Where(pair => rights.Contains(pair.Value))
            .Select(pair => "/" + pair.Key)
            .Distinct()
            .OrderBy(name => name);
        return "UPSGuard commands you can use:\n" + string.Join(" ", available) +
               "\n\nSend /status for the current plug state.";
    }

    private string CancelText()
    {
        if (_host.ShutdownAt is null)
            return "Nothing is pending - no shutdown to cancel.";
        _host.RequestCancel("cancelled from Telegram");
        return "Shutdown cancelled.";
    }

    private string PauseText()
    {
        if (_host.MonitoringPaused)
            return "Monitoring is already paused.";
        _host.RequestPause();
        return "Monitoring paused. Send /resume to start checking again.";
    }

    private string ResumeText()
    {
        if (!_host.MonitoringPaused)
            return "Monitoring is already running.";
        _host.RequestResume();
        return "Monitoring resumed.";
    }

    public void Dispose() => _client.Dispose();
}
