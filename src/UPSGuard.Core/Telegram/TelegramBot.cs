using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Notify;

namespace UPSGuard.Core.Telegram;

/// <summary>
/// Long-polls Telegram, authenticates the sender, runs /run exec sessions and
/// hands everything else to <see cref="CommandRouter"/>.
/// </summary>
public sealed class TelegramBot : IDisposable
{
    private const double ExecTtlSeconds = 600;
    private const double RejectReplyCooldown = 60;

    private readonly TelegramClient _client;
    private readonly TelegramConfig _telegram;
    private readonly IBotHost _host;
    private readonly Log _log;
    private readonly CommandRouter _router;
    private readonly Dictionary<long, ExecSession> _exec = new();
    private readonly Dictionary<long, DateTime> _rejected = new();
    private long _offset;

    public TelegramBot(
        TelegramClient client,
        TelegramConfig telegram,
        IBotHost host,
        Log log)
    {
        _client = client;
        _telegram = telegram;
        _host = host;
        _log = log;
        _router = new CommandRouter(host, log);
    }

    private sealed class ExecSession
    {
        public string State { get; set; } = "await";
        public string Level { get; set; } = "user";
        public DateTime Deadline { get; set; }
        public List<long> MessageIds { get; } = new();
        public string ChatId { get; set; } = "";
    }

    public async Task RunAsync(CancellationToken token)
    {
        _log.Info("Telegram command loop started");
        await SkipBacklogAsync(token).ConfigureAwait(false);
        await RegisterCommandsAsync(token).ConfigureAwait(false);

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
                await ExpireExecAsync().ConfigureAwait(false);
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

    private async Task RegisterCommandsAsync(CancellationToken token)
    {
        var commands = new (string Command, string Description)[]
        {
            ("menu", "Tap-through control panel"),
            ("start", "Open the button menu"),
            ("status", "State, sensors and countdown"),
            ("plugs", "Every monitored sensor"),
            ("last", "How the PC went down last time"),
            ("history", "Outages, restores and cancellations"),
            ("update", "Installed version and latest release"),
            ("whoami", "Show your Telegram id and rights"),
            ("help", "What this bot can do"),
            ("timer", "Auto-shutdown on or off"),
            ("delay", "How long to wait before shutting down"),
            ("pause", "Stop watching for power loss"),
            ("resume", "Start watching again"),
            ("dnd", "Silence the PC alarm"),
            ("name", "Name a sensor"),
            ("alert", "Preview the full-screen alert"),
            ("audio", "Switch the playback device"),
            ("sessions", "Console and RDP sessions"),
            ("rdp", "Disconnect RDP sessions"),
            ("streamfix", "Repair stuck stream helpers"),
            ("users", "People and their rights"),
            ("shutdown", "Power the PC off"),
            ("restart", "Reboot the PC"),
            ("sleep", "Suspend the PC"),
            ("hibernate", "Hibernate the PC"),
            ("run", "Open a shell session"),
            ("readonly", "Exec read-only mode"),
            ("cancel", "Undo a countdown"),
        };
        await _client.SetMyCommandsAsync(commands, token).ConfigureAwait(false);
    }

    private async Task HandleAsync(TgUpdate update, CancellationToken token)
    {
        var message = update.Message;
        var callback = update.CallbackQuery;
        if (message is null && callback is null)
            return;

        var sender = message?.From ?? callback?.From;
        if (sender is null || sender.IsBot)
            return;

        var chatId = (message?.Chat.Id ?? callback?.Message?.Chat.Id ?? 0).ToString();
        var rights = Permissions.RightsFor(_telegram, sender.Id);
        var callbackId = callback?.Id;

        if (rights is null)
        {
            _log.Warn($"Ignored a command from {sender.Id} ({sender.FirstName}): not authorised");
            if (callbackId is not null)
                await _client.AnswerCallbackAsync(callbackId, "This is a private bot - not authenticated", token)
                    .ConfigureAwait(false);
            if (ShouldReject(sender.Id))
            {
                await _client.SendMessageAsync(chatId,
                    "This bot is private. Ask the owner of the PC for access.", token)
                    .ConfigureAwait(false);
            }
            return;
        }

        var owner = Permissions.OwnerId(_telegram) == sender.Id;
        var text = (message?.Text ?? "").Trim();
        var data = callback?.Data ?? "";
        var answer = "OK";

        try
        {
            // The Cancel button on an alert.
            if (data == "cancel" || (text.Length > 0 && !text.StartsWith('/') &&
                                      text.Equals("cancel", StringComparison.OrdinalIgnoreCase) &&
                                      _execSessionsForChat(chatId) is null))
            {
                if (!rights.Contains("power"))
                {
                    answer = "You do not have the power right";
                    await SendAsync(chatId,
                        "You do not have the power right, so you cannot cancel. " +
                        "Send /status to see what is happening.", null, token).ConfigureAwait(false);
                    return;
                }
                _host.RequestCancel("cancelled from Telegram");
                answer = "Cancelling shutdown";
                return;
            }

            // /run sessions own plain text before anything else.
            if (callbackId is null && await ExecIncomingAsync(
                    text, chatId, sender.Id, owner, message?.MessageId, token)
                    .ConfigureAwait(false))
                return;

            if (data.StartsWith("exec:", StringComparison.Ordinal))
            {
                await ExecCallbackAsync(data, chatId, sender.Id, rights, owner, token).ConfigureAwait(false);
                return;
            }

            // A name or Telegram id the bot asked for in a previous screen.
            if (callbackId is null && text.Length > 0 && !text.StartsWith('/'))
            {
                var pending = _router.TryPendingInput(sender.Id, text, rights, owner);
                if (pending is not null)
                {
                    await SendAsync(chatId, pending.Text, pending.Buttons, token).ConfigureAwait(false);
                    return;
                }
            }

            if (data.Length == 0 && !text.StartsWith('/'))
                return;

            _log.Info($"Command from {sender.Id} ({sender.FirstName}): {(data.Length > 0 ? data : text)}");
            var reply = _router.Handle(data.Length > 0 ? data : text,
                sender.Id, rights, owner, sender.FirstName);
            // Button presses edit their own message, so the chat behaves like an
            // app instead of filling up with every screen you visited.
            var editId = callback?.Message?.MessageId;
            if (!await RespondAsync(chatId, editId, reply.Text, reply.Buttons, token)
                    .ConfigureAwait(false))
            {
                await SendAsync(chatId, reply.Text, reply.Buttons, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Telegram command failed", ex);
            await SendAsync(chatId, "Command failed - see the UPSGuard log on the PC.", null, token)
                .ConfigureAwait(false);
        }
        finally
        {
            if (callbackId is not null)
                await _client.AnswerCallbackAsync(callbackId, answer, token).ConfigureAwait(false);
        }
    }

    private ExecSession? _execSessionsForChat(string chatId) =>
        _exec.Values.FirstOrDefault(session => session.ChatId == chatId);

    private async Task<bool> RespondAsync(
        string chatId, long? editId, string text,
        IReadOnlyList<IReadOnlyList<TgButton>>? buttons, CancellationToken token)
    {
        if (editId is not > 0)
            return false;
        return await _client.EditMessageAsync(chatId, editId.Value, text, buttons, token)
            .ConfigureAwait(false);
    }

    private bool ShouldReject(long senderId)
    {
        var now = DateTime.UtcNow;
        if (_rejected.TryGetValue(senderId, out var last) &&
            (now - last).TotalSeconds < RejectReplyCooldown)
            return false;
        _rejected[senderId] = now;
        if (_rejected.Count > 200)
        {
            var cutoff = now.AddSeconds(-RejectReplyCooldown);
            foreach (var key in _rejected.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToList())
                _rejected.Remove(key);
        }
        return true;
    }

    private async Task<bool> ExecIncomingAsync(
        string text, string chatId, long senderId, bool owner, long? messageId,
        CancellationToken token)
    {
        if (text.Length == 0)
            return false;

        var low = text.ToLowerInvariant();
        var parts = low.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && parts[0] == "/run")
        {
            await ExecRunAsync(string.Join(" ", parts.Skip(1)), chatId, senderId, owner, messageId, token)
                .ConfigureAwait(false);
            return true;
        }
        if (text.StartsWith('/'))
            return false;

        if (!_exec.TryGetValue(senderId, out var session))
            return false;

        if (session.State == "await")
        {
            // Wipe the bot's prompt and the password message itself. A password
            // should never stay visible in the chat history.
            await WipeTrackedAsync(session, token).ConfigureAwait(false);
            if (messageId is > 0)
                await _client.DeleteMessageAsync(chatId, messageId.Value, token).ConfigureAwait(false);

            if (PasswordOk(session.Level, text))
            {
                session.State = "open";
                session.Deadline = DateTime.UtcNow.AddSeconds(ExecTtlSeconds);
                var scope = session.Level == "admin" ? "admin (elevated)" : "user";
                await ExecSendAsync(session,
                    $"<b>Exec session open</b> ({scope} rights).\n" +
                    "Send shell commands as plain messages - they run as " +
                    (session.Level == "admin" ? "an elevated" : "the UPSGuard user") +
                    " account. Tap <b>Close session</b> to close and wipe this chat. " +
                    "Auto-closes after 10 min idle.", token).ConfigureAwait(false);
            }
            else
            {
                await ExecCloseAsync(senderId, "Wrong exec password - session closed and wiped.", token)
                    .ConfigureAwait(false);
            }
            return true;
        }

        session.Deadline = DateTime.UtcNow.AddSeconds(ExecTtlSeconds);
        if (low is "lock" or "exit" or "done" or "close" or "logout")
        {
            if (messageId is > 0)
                await _client.DeleteMessageAsync(chatId, messageId.Value, token).ConfigureAwait(false);
            await ExecCloseAsync(senderId, "Exec session closed - wiped.", token).ConfigureAwait(false);
            return true;
        }

        // Remember the command too, so closing the session wipes the whole
        // conversation rather than only the bot's replies.
        if (messageId is > 0)
            session.MessageIds.Add(messageId.Value);
        var output = _host.ExecCommand(text);
        await ExecSendAsync(session, output, token).ConfigureAwait(false);
        return true;
    }

    private async Task WipeTrackedAsync(ExecSession session, CancellationToken token)
    {
        var ids = session.MessageIds.ToList();
        session.MessageIds.Clear();
        foreach (var id in ids)
            await _client.DeleteMessageAsync(session.ChatId, id, token).ConfigureAwait(false);
    }

    private async Task ExecRunAsync(
        string argument, string chatId, long senderId, bool owner, long? messageId,
        CancellationToken token)
    {
        var arg = argument.Trim().ToLowerInvariant();
        _exec.TryGetValue(senderId, out var session);

        if (arg is "lock" or "close" or "exit" or "done" or "off")
        {
            if (session is not null)
                await ExecCloseAsync(senderId, "Exec session closed - wiped.", token).ConfigureAwait(false);
            else
                await SendAsync(chatId, "No exec session is open.", null, token).ConfigureAwait(false);
            return;
        }
        if (arg is not ("" or "admin"))
        {
            await SendAsync(chatId,
                "Usage: <code>/run</code> for a user-level session or " +
                "<code>/run admin</code> for an elevated one, <code>/run lock</code> to close.",
                null, token).ConfigureAwait(false);
            return;
        }

        var level = arg == "admin" ? "admin" : "user";
        if (session is { State: "await" } && session.Level == level)
        {
            session.Deadline = DateTime.UtcNow.AddSeconds(ExecTtlSeconds);
            await ExecSendAsync(session, "Still waiting for the exec password.", token).ConfigureAwait(false);
            return;
        }
        if (session is { State: "await" })
        {
            await ExecCloseAsync(senderId, "Exec session closed - wiped.", token).ConfigureAwait(false);
            session = null;
        }
        if (session is { State: "open" })
        {
            await SendAsync(chatId,
                "An exec session is already open - send commands as plain messages, or type " +
                "<code>lock</code> to close it.", null, token).ConfigureAwait(false);
            return;
        }
        if (!owner)
        {
            await SendAsync(chatId, "Only the owner can open an exec session.", null, token)
                .ConfigureAwait(false);
            return;
        }
        var password = level == "admin" ? _telegram.ExecAdminPassword : _telegram.ExecPassword;
        if (password.Length == 0)
        {
            await SendAsync(chatId,
                "Exec sessions are disabled - set the exec password in UPSGuard settings " +
                "(Alerts > Telegram).", null, token).ConfigureAwait(false);
            return;
        }
        if (level == "admin" && !IsElevated())
        {
            await SendAsync(chatId,
                "Admin exec needs UPSGuard itself to run elevated (e.g. as a service or " +
                "'Run as administrator'). It is not elevated right now, so /run admin is unavailable.",
                null, token).ConfigureAwait(false);
            return;
        }

        var fresh = new ExecSession
        {
            State = "await",
            Level = level,
            Deadline = DateTime.UtcNow.AddSeconds(ExecTtlSeconds),
            ChatId = chatId,
        };
        if (messageId is > 0)
            fresh.MessageIds.Add(messageId.Value);
        _exec[senderId] = fresh;
        var text = level == "admin"
            ? "<b>Admin exec session</b>\nSend the <b>admin</b> exec password. Commands run " +
              "with UPSGuard's own rights. Wrong password closes the session. Auto-expires in 10 min."
            : "<b>Exec session</b>\nSend the exec password. Commands run with UPSGuard's own " +
              "rights. Wrong password closes the session. Auto-expires in 10 min.";
        await ExecSendAsync(fresh, text, token).ConfigureAwait(false);
    }

    private async Task ExecCallbackAsync(
        string data, string chatId, long senderId, HashSet<string> rights, bool owner,
        CancellationToken token)
    {
        _exec.TryGetValue(senderId, out var session);
        if (!rights.Contains("exec"))
        {
            if (session is not null)
                await ExecCloseAsync(senderId,
                    "Exec rights were removed - session closed and wiped.", token).ConfigureAwait(false);
            else
                await SendAsync(chatId, "You do not have that right.", null, token).ConfigureAwait(false);
            return;
        }

        var action = data.Split(':', 2).ElementAtOrDefault(1) ?? "";
        switch (action)
        {
            case "lock":
                if (session is not null)
                    await ExecCloseAsync(senderId, "Exec session closed - wiped.", token).ConfigureAwait(false);
                else
                    await SendAsync(chatId, "No exec session is open.", null, token).ConfigureAwait(false);
                break;
            case "cancel":
                if (session is { State: "await" })
                    await ExecCloseAsync(senderId, "Exec session cancelled.", token).ConfigureAwait(false);
                break;
            case "open" or "openadmin" or "toggle":
                if (action == "toggle")
                {
                    if (session is { State: "open" })
                    {
                        await ExecCloseAsync(senderId, "Exec session closed - wiped.", token)
                            .ConfigureAwait(false);
                        return;
                    }
                    if (session is not null)
                    {
                        await ExecSendAsync(session, "Still waiting for the exec password.", token)
                            .ConfigureAwait(false);
                        return;
                    }
                    action = "open";
                }
                await ExecRunAsync(action == "openadmin" ? "admin" : "", chatId, senderId, owner, null, token)
                    .ConfigureAwait(false);
                break;
        }
    }

    private bool PasswordOk(string level, string attempt)
    {
        var expected = level == "admin" ? _telegram.ExecAdminPassword : _telegram.ExecPassword;
        if (expected.Length == 0)
            return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(attempt.Trim()));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private async Task ExecSendAsync(ExecSession session, string text, CancellationToken token)
    {
        var buttons = session.State == "await"
            ? new[] { new[] { new TgButton("Cancel", "exec:cancel") } }
            : new[] { new[] { new TgButton("Close session", "exec:lock") } };
        var id = await _client.SendMessageReturningIdAsync(
            session.ChatId, text, "HTML", buttons, token).ConfigureAwait(false);
        if (id is > 0)
            session.MessageIds.Add(id.Value);
    }

    private async Task ExecCloseAsync(long senderId, string note, CancellationToken token)
    {
        if (!_exec.Remove(senderId, out var session))
            return;
        foreach (var id in session.MessageIds)
            await _client.DeleteMessageAsync(session.ChatId, id, token).ConfigureAwait(false);
        await SendAsync(session.ChatId, note, null, token).ConfigureAwait(false);
    }

    private async Task ExpireExecAsync()
    {
        var now = DateTime.UtcNow;
        foreach (var key in _exec
                     .Where(pair => pair.Value.Deadline < now)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            await ExecCloseAsync(key, "Exec session expired after 10 min idle - wiped.",
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private Task SendAsync(
        string chatId, string text, IReadOnlyList<IReadOnlyList<TgButton>>? buttons,
        CancellationToken token) =>
        _client.SendMessageAsync(chatId, text, "HTML", buttons, silent: false, token);

    public void Dispose() => _client.Dispose();
}
