using System.Text;
using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Notify;
using UPSGuard.Core.Quiet;

namespace UPSGuard.Core.Telegram;

public sealed record Reply(
    string Text,
    IReadOnlyList<IReadOnlyList<TgButton>>? Buttons = null);

/// <summary>
/// Turns one Telegram message or button press into a reply. Rights are checked
/// here; the transport (TelegramBot) only authenticates the sender.
/// </summary>
public sealed class CommandRouter
{
    private const double ConfirmTtlSeconds = 120;
    private const double MinDelaySeconds = 10;
    private const int MaxAlertSeconds = 120;

    private readonly IBotHost _host;
    private readonly Log _log;
    private readonly Dictionary<string, PendingAction> _pending = new();

    public CommandRouter(IBotHost host, Log log)
    {
        _host = host;
        _log = log;
    }

    private sealed record PendingAction(
        string Action, double Seconds, DateTime Expires, long SenderId);

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["shutdown"] = "shut down",
        ["restart"] = "restart",
        ["sleep"] = "sleep",
        ["hibernate"] = "hibernate",
        ["disconnect-rdp"] = "disconnect RDP sessions",
        ["rdp-fix"] = "disconnect RDP and repair stream helpers",
        ["streamfix"] = "repair stream helpers",
    };

    private static readonly IReadOnlyList<IReadOnlyList<TgButton>> MenuOnly =
        new[] { new[] { new TgButton("Menu", "menu:menu") } };

    public Reply Handle(
        string raw,
        long senderId,
        HashSet<string> perms,
        bool owner,
        string senderName)
    {
        var text = (raw ?? "").Trim();

        if (text.StartsWith("cmd:", StringComparison.Ordinal))
            return Callback(text, senderId, perms);
        if (text.StartsWith("menu:", StringComparison.Ordinal))
            return MenuAction(text["menu:".Length..], senderId, perms, owner);
        if (text.StartsWith("delay:", StringComparison.Ordinal))
        {
            if (!perms.Contains("policy"))
                return Denied("policy");
            return SetDelay(text["delay:".Length..]);
        }

        var space = text.IndexOf(' ');
        var name = space < 0 ? text : text[..space];
        var arguments = space < 0 ? "" : text[(space + 1)..].Trim();
        var command = name.TrimStart('/').Split('@')[0].Trim().ToLowerInvariant();

        if (command.Length == 0)
            return new Reply("Send /help to see what this bot can do.", MenuOnly);

        if (command == "users" && !owner)
            return new Reply("Only the owner can manage people and rights.", MenuOnly);

        if (Permissions.Commands.TryGetValue(command, out var required) &&
            !perms.Contains(required))
            return Denied(required);

        try
        {
            return command switch
            {
                "status" => Status(),
                "plugs" => Plugs(perms),
                "last" => Last(),
                "menu" => Menu(perms, owner),
                "help" => new Reply(HelpText, MenuOnly),
                "timer" => Timer(arguments),
                "delay" => arguments.Length == 0 ? DelayPicker() : SetDelay(arguments),
                "pause" => Pause(),
                "resume" => Resume(),
                "dnd" => Dnd(arguments),
                "name" => Name(arguments, perms),
                "alert" => TestAlert(arguments),
                "sessions" => new Reply(_host.SessionsText(), RdpButtons(perms)),
                "rdp" => Rdp(arguments),
                "rdpfix" => Offer("rdp-fix", 0, senderId),
                "streamfix" => Offer("streamfix", 0, senderId),
                "audio" => new Reply(arguments.Length == 0 ? _host.AudioList() : _host.AudioSwitch(arguments), MenuOnly),
                "readonly" => ReadOnly(arguments),
                "run" => new Reply(RunText(), MenuOnly),
                "shutdown" => Offer("shutdown", ParseDuration(arguments, 5), senderId),
                "restart" => Offer("restart", ParseDuration(arguments, 2), senderId),
                "sleep" => Offer("sleep", 0, senderId),
                "hibernate" => Offer("hibernate", 0, senderId),
                "cancel" => new Reply("Done. " + _host.RemoteCancel(), MenuOnly),
                "users" => Users(arguments),
                _ => new Reply(
                    $"Unknown command <code>{Alert.EscapeHtml(text[..Math.Min(text.Length, 32)])}</code>.\n\n{HelpText}",
                    MenuOnly),
            };
        }
        catch (Exception ex)
        {
            _log.Error($"Command /{command} failed", ex);
            return new Reply($"/{command} failed: {Alert.EscapeHtml(ex.Message)}", MenuOnly);
        }
    }

    private static Reply Denied(string right)
    {
        var what = Permissions.Catalog.GetValueOrDefault(right, right);
        return new Reply($"You do not have that right.\nIt needs {right} - {what}.", MenuOnly);
    }

    // -- status -------------------------------------------------------------- #

    private Reply Status()
    {
        var snapshot = _host.Snapshot;
        var lines = new List<string> { $"<b>{Alert.EscapeHtml(_host.HostName)}</b> - v{_host.Version}" };

        if (_host.MonitoringPaused)
            lines.Add("Monitoring: <b>PAUSED</b> - an outage will not shut this PC down");
        else if (snapshot.State == MonitorState.Offline)
            lines.Add("<b>POWER OUTAGE</b> - counting down");
        else
            lines.Add("Monitoring: <b>armed</b>");

        if (snapshot.LastGroup is { } group)
        {
            lines.Add($"Plugs: {(group.Reachable ? "UP" : "<b>ALL DOWN</b>")}");
            foreach (var result in group.Results)
                lines.Add("  " + Alert.EscapeHtml(
                    $"{group.NameFor(result)} ({result.Host}) - {(result.Reachable ? "up" : "DOWN")}"));
        }
        else
        {
            lines.Add("Plugs: not probed yet");
        }

        lines.Add($"Grace period: {_host.ShutdownDelaySeconds / 60:0} min");
        lines.Add(_host.TimerEnabled
            ? "Auto-shutdown timer: <b>ON</b>"
            : "Auto-shutdown timer: <b>OFF</b> (alerts only, the PC stays on)");
        lines.Add($"Alarm DND: {QuietHours.MuteText()}");
        if (_host.Dnd.Enabled)
            lines.Add("  " + QuietHours.ScheduleText(_host.Dnd));
        if (_host.DryRun)
            lines.Add("<i>DRY RUN - power actions are simulated</i>");
        return new Reply(string.Join("\n", lines), MenuOnly);
    }

    private Reply Plugs(HashSet<string> perms)
    {
        var entries = _host.PlugEntries();
        if (entries.Count == 0)
            return new Reply(
                "No plugs are configured yet.\nOpen Settings > Plugs on the PC, or run --discover.",
                MenuOnly);

        var group = _host.Snapshot.LastGroup;
        var lines = new List<string> { "<b>Monitored plugs</b>" };
        foreach (var entry in entries)
        {
            var result = group?.Results.FirstOrDefault(r =>
                string.Equals(r.Host, entry.Host, StringComparison.OrdinalIgnoreCase));
            var state = result is null ? "not checked" : result.Reachable ? "up" : "<b>DOWN</b>";
            lines.Add($"{entry.Number}. <b>{Alert.EscapeHtml(entry.DisplayName)}</b> - {state}");
            lines.Add($"    <code>{Alert.EscapeHtml(entry.Host)}</code>");
        }
        if (perms.Contains("names"))
            lines.Add("\nRename with <code>/name 1 Desk plug</code>, or <code>/name 1 clear</code>.");
        return new Reply(string.Join("\n", lines), MenuOnly);
    }

    private Reply Last()
    {
        var text = new StringBuilder("<b>Last exit</b>\n");
        text.Append(_host.LastExitText.Length > 0
            ? Alert.EscapeHtml(_host.LastExitText)
            : "No record yet - it appears after the next restart.");
        text.Append('\n');
        if (_host.StartedAt is { } started)
        {
            var age = DateTimeOffset.Now - started;
            text.Append("\n<b>This run</b>\n");
            text.Append($"Started {started.LocalDateTime:dd MMM HH:mm} ({Uptime(age)} ago).\n");
        }
        if (_host.PendingAlerts > 0)
        {
            var plural = _host.PendingAlerts == 1 ? "message" : "messages";
            text.Append($"\n<i>{_host.PendingAlerts} {plural} still queued for delivery.</i>\n");
        }
        text.Append($"\n<i>UPSGuard {_host.Version}</i>");
        return new Reply(text.ToString(),
            new[] { new[] { new TgButton("Status", "menu:status"), new TgButton("Menu", "menu:menu") } });
    }

    private static string Uptime(TimeSpan age)
    {
        if (age.TotalDays >= 1)
            return $"{(int)age.TotalDays}d {age.Hours}h";
        if (age.TotalHours >= 1)
            return $"{(int)age.TotalHours}h {age.Minutes:00}m";
        return $"{Math.Max(0, (int)age.TotalMinutes)}m";
    }

    // -- menu ---------------------------------------------------------------- #

    private Reply Menu(HashSet<string> perms, bool owner)
    {
        var snapshot = _host.Snapshot;
        var watch = _host.MonitoringPaused
            ? "PAUSED - an outage will not power this PC down"
            : _host.ShutdownAt is { } at
                ? $"POWER OUTAGE - shutting down in {Math.Max(0, (int)(at - DateTimeOffset.Now).TotalMinutes)}:" +
                  $"{Math.Max(0, (at - DateTimeOffset.Now).Seconds):00}"
                : "armed and watching";
        var plugs = snapshot.LastGroup is null
            ? "not checked yet"
            : snapshot.LastGroup.Reachable ? "all up" : "ALL DOWN";
        var timer = _host.TimerEnabled
            ? $"ON - waits {DurationText(_host.ShutdownDelaySeconds)}"
            : "OFF - alerts only, never powers off";
        var footer = perms.Count > 1
            ? "Tap an option. Power actions ask for confirmation first."
            : "You have view-only access. Ask the owner for more rights.";

        var text =
            $"<b>{Alert.EscapeHtml(_host.HostName)}</b>\n" +
            $"Watching: {watch}\n" +
            $"Plugs: {plugs}\n" +
            $"Auto-shutdown: {timer}\n" +
            $"Exec read-only: {(_host.ReadOnlyExec ? "<b>ON</b>" : "off")}\n\n" +
            footer;
        return new Reply(text, MenuButtons(perms, owner));
    }

    private IReadOnlyList<IReadOnlyList<TgButton>> MenuButtons(HashSet<string> perms, bool owner)
    {
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Status", "menu:status"), new TgButton("Last exit", "menu:last") },
            new[] { new TgButton("Plugs", "menu:plugs"), new TgButton("Help", "menu:help") },
        };
        if (perms.Contains("alert"))
            rows.Add(new[] { new TgButton("Test alert", "menu:alert") });
        if (perms.Contains("policy"))
        {
            rows.Add(new[]
            {
                new TgButton($"Timer: {(_host.TimerEnabled ? "ON" : "OFF")}", "menu:timer"),
                new TgButton($"Delay: {Math.Max(1, (int)_host.ShutdownDelaySeconds / 60)} min", "menu:delay"),
            });
        }
        if (perms.Contains("alarm"))
            rows.Add(new[] { new TgButton($"Alarm DND: {(QuietHours.ActiveMode(_host.Dnd) is null ? "off" : "on")}", "menu:dnd") });
        if (owner)
            rows.Add(new[] { new TgButton("People", "menu:users") });
        if (perms.Contains("sessions") || perms.Contains("remote"))
        {
            var row = new List<TgButton>();
            if (perms.Contains("sessions"))
                row.Add(new TgButton("PC sessions", "menu:sessions"));
            row.Add(new TgButton("Disconnect RDP", "menu:rdpdisc"));
            if (perms.Contains("remote"))
                row.Add(new TgButton("Fix streams", "menu:rdpfix"));
            rows.Add(row);
        }
        if (perms.Contains("audio"))
            rows.Add(new[] { new TgButton("Audio output", "menu:audio") });
        if (perms.Contains("exec"))
        {
            rows.Add(new[]
            {
                new TgButton($"Exec RO: {(_host.ReadOnlyExec ? "ON" : "OFF")}", "menu:readonly"),
                new TgButton("Exec", "exec:open"),
            });
        }
        if (perms.Contains("policy"))
        {
            rows.Add(new[]
            {
                new TgButton("Stop watching", "menu:pause"),
                new TgButton("Resume watching", "menu:resume"),
            });
        }
        if (perms.Contains("power"))
        {
            rows.Add(new[] { new TgButton("Shut down", "menu:shutdown"), new TgButton("Restart", "menu:restart") });
            rows.Add(new[] { new TgButton("Sleep", "menu:sleep"), new TgButton("Hibernate", "menu:hibernate") });
            rows.Add(new[] { new TgButton("Cancel countdown", "menu:cancel") });
        }
        return rows;
    }

    private Reply MenuAction(string action, long senderId, HashSet<string> perms, bool owner)
    {
        var key = action.ToLowerInvariant();
        if (key == "users" && !owner)
            return new Reply("Only the owner can manage people and rights.", MenuOnly);

        var required = key switch
        {
            "users" => null,
            "readonly" or "readonlyon" or "readonlyoff" or "exec" => "exec",
            "timer" or "delay" or "pause" or "resume" => "policy",
            "dnd" or "dnd1h" or "dnd4h" or "dndalways" or "dndoff" or "dndschedule" => "alarm",
            "alert" => "alert",
            "rdpdisc" or "rdpfix" => "remote",
            "audio" or "audiolocal" or "audiosteam" => "audio",
            "sessions" => "sessions",
            _ => "view",
        };
        if (required is not null && !perms.Contains(required))
            return Denied(required);

        return key switch
        {
            "readonly" => ReadOnly(""),
            "readonlyon" => ReadOnly("on"),
            "readonlyoff" => ReadOnly("off"),
            "exec" => new Reply(ExecHelpText, MenuOnly),
            "timer" => ToggleTimer(),
            "delay" => DelayPicker(),
            "dnd" => Dnd(""),
            "dnd1h" => Dnd("1h"),
            "dnd4h" => Dnd("4h"),
            "dndalways" => Dnd("always"),
            "dndoff" => Dnd("off"),
            "dndschedule" => Dnd("schedule toggle"),
            "rdpdisc" => Offer("disconnect-rdp", 0, senderId),
            "rdpfix" => Offer("rdp-fix", 0, senderId),
            "audio" => new Reply(_host.AudioList(), MenuOnly),
            "audiolocal" => new Reply(_host.AudioSwitch("local"), MenuOnly),
            "audiosteam" => new Reply(_host.AudioSwitch("stream"), MenuOnly),
            "alert" => TestAlert(""),
            "pause" => Pause(),
            "resume" => Resume(),
            "shutdown" => Offer("shutdown", ParseDuration("", 5), senderId),
            "restart" => Offer("restart", ParseDuration("", 2), senderId),
            "sleep" => Offer("sleep", 0, senderId),
            "hibernate" => Offer("hibernate", 0, senderId),
            "cancel" => new Reply("Done. " + _host.RemoteCancel(), MenuOnly),
            "users" => Users(""),
            _ => Handle(key, senderId, perms, owner, ""),
        };
    }

    // -- timer and delay ----------------------------------------------------- #

    private Reply Timer(string arguments)
    {
        var arg = arguments.Trim().ToLowerInvariant();
        if (arg is "on" or "off")
        {
            _host.SetTimer(arg == "on");
            return TimerReply("");
        }
        if (arg.Length == 0 || arg == "status")
            return TimerReply("");
        return TimerReply(
            $"<code>{Alert.EscapeHtml(arg[..Math.Min(arg.Length, 16)])}</code> is not a timer setting - " +
            "use <b>/timer on</b> or <b>/timer off</b>.\n\n");
    }

    private Reply ToggleTimer()
    {
        _host.SetTimer(!_host.TimerEnabled);
        return TimerReply("");
    }

    private Reply TimerReply(string prefix)
    {
        var text = _host.TimerEnabled
            ? "Done - the auto-shutdown timer is <b>ON</b>.\n" +
              $"After an outage it alerts you, waits {DurationText(_host.ShutdownDelaySeconds)}, then powers the PC down."
            : "Done - the auto-shutdown timer is <b>OFF</b>.\n" +
              "Outages still alert loudly, but this PC will never power itself off.";
        var buttons = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton(_host.TimerEnabled ? "Turn OFF" : "Turn ON", "menu:timer") },
            new[] { new TgButton("Change delay", "menu:delay") },
            new[] { new TgButton("Menu", "menu:menu") },
        };
        return new Reply(prefix + text, buttons);
    }

    private Reply DelayPicker()
    {
        var rows = new List<IReadOnlyList<TgButton>>();
        var choices = new[] { 2, 5, 10, 15, 30, 60 };
        for (var i = 0; i < choices.Length; i += 3)
        {
            rows.Add(choices.Skip(i).Take(3)
                .Select(minutes => new TgButton($"{minutes} min", $"delay:{minutes * 60}"))
                .ToArray());
        }
        rows.Add(new[] { new TgButton("Menu", "menu:menu") });
        return new Reply(
            $"Shutdown delay is <b>{DurationText(_host.ShutdownDelaySeconds)}</b>. Pick a new one:",
            rows);
    }

    private Reply SetDelay(string raw)
    {
        var seconds = ParseDuration(raw, Math.Max(1, (int)_host.ShutdownDelaySeconds / 60));
        _host.SetDelay(Math.Max(30, seconds));
        var prefix = _host.TimerEnabled
            ? ""
            : "<i>The timer is off, so this only matters once you turn it back on.</i>\n";
        return new Reply(
            $"{prefix}Done - the shutdown delay is now <b>{DurationText(_host.ShutdownDelaySeconds)}</b> " +
            $"(timer {(_host.TimerEnabled ? "on" : "off")}). It applies from the next outage.",
            new[]
            {
                new[] { new TgButton("Change delay", "menu:delay") },
                new[] { new TgButton("Menu", "menu:menu") },
            });
    }

    // -- pause / resume ------------------------------------------------------ #

    private Reply Pause()
    {
        _host.RequestPause();
        return new Reply(
            "Done - monitoring is paused.\n" +
            "This PC will not shut down on power loss until you send /resume.", MenuOnly);
    }

    private Reply Resume()
    {
        _host.RequestResume();
        return new Reply("Done - monitoring resumed. Watching the plugs again.", MenuOnly);
    }

    // -- DND ----------------------------------------------------------------- #

    private Reply Dnd(string arguments)
    {
        var arg = arguments.Trim();
        var lowered = arg.ToLowerInvariant();
        string message;

        if (lowered.Length == 0 || lowered == "status")
        {
            return new Reply(
                $"<b>Alarm DND (this PC)</b>\n{QuietHours.StatusText(_host.Dnd)}\n\n" +
                "Telegram alerts are never affected.",
                DndButtons());
        }
        if (lowered is "off" or "unmute" or "stop")
        {
            message = _host.UnmuteAlarm();
        }
        else if (lowered is "always" or "on")
        {
            message = _host.MuteAlarm(0, QuietHours.ModeSilent);
        }
        else if (lowered.StartsWith("schedule", StringComparison.Ordinal))
        {
            var rest = arg["schedule".Length..].Trim();
            if (rest.Length == 0 || rest.Equals("toggle", StringComparison.OrdinalIgnoreCase))
                message = _host.SetDndSchedule(!_host.Dnd.Enabled);
            else if (rest.Equals("on", StringComparison.OrdinalIgnoreCase))
                message = _host.SetDndSchedule(true);
            else if (rest.Equals("off", StringComparison.OrdinalIgnoreCase))
                message = _host.SetDndSchedule(false);
            else
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    rest, @"^(\d{1,2}:\d{2})\s*(?:-|to|until)\s*(\d{1,2}:\d{2})$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!match.Success)
                    return new Reply(
                        "Use <code>/dnd schedule 22:00-07:00</code>, or <code>/dnd schedule on</code> / <code>off</code>.",
                        DndButtons());
                var start = QuietHours.ParseHhmm(match.Groups[1].Value, -1);
                var end = QuietHours.ParseHhmm(match.Groups[2].Value, -1);
                if (start < 0 || end < 0)
                    return new Reply("Those times are not valid. Use 24-hour HH:MM, e.g. 22:00.", DndButtons());
                message = _host.SetDndWindow(QuietHours.FormatHhmm(start), QuietHours.FormatHhmm(end));
            }
        }
        else if (lowered.StartsWith("mode", StringComparison.Ordinal))
        {
            var rest = arg["mode".Length..].Trim().ToLowerInvariant();
            if (rest is not ("silent" or "all"))
                return new Reply(
                    "Use <code>/dnd mode silent</code> (no beep, toast still shows) or " +
                    "<code>/dnd mode all</code> (no beep, no toast).", DndButtons());
            message = _host.SetDndMode(rest);
        }
        else if (lowered.StartsWith("keep", StringComparison.Ordinal))
        {
            var rest = arg["keep".Length..].Trim().ToLowerInvariant();
            if (rest is not ("on" or "off"))
                return new Reply(
                    "Use <code>/dnd keep on</code> to still beep on a real power cut, or " +
                    "<code>/dnd keep off</code> for total silence.", DndButtons());
            message = _host.SetDndKeep(rest == "on");
        }
        else
        {
            var seconds = ParseDuration(arg, 60);
            var minutes = Math.Max(1, Math.Round(seconds / 60.0));
            message = _host.MuteAlarm(minutes, QuietHours.ModeSilent);
        }

        return new Reply($"{message}\n\n{QuietHours.StatusText(_host.Dnd)}", DndButtons());
    }

    private static IReadOnlyList<IReadOnlyList<TgButton>> DndButtons() => new[]
    {
        new[] { new TgButton("Silence 1 hour", "menu:dnd1h"), new TgButton("Silence 4 hours", "menu:dnd4h") },
        new[] { new TgButton("Until I turn it back on", "menu:dndalways"), new TgButton("Alarm back on", "menu:dndoff") },
        new[] { new TgButton("Quiet hours on/off", "menu:dndschedule") },
        new[] { new TgButton("Menu", "menu:menu") },
    };

    // -- names --------------------------------------------------------------- #

    private Reply Name(string arguments, HashSet<string> perms)
    {
        if (arguments.Length == 0)
            return Plugs(perms);
        var space = arguments.IndexOf(' ');
        var selector = space < 0 ? arguments : arguments[..space];
        var name = space < 0 ? "" : arguments[(space + 1)..].Trim();
        if (name.Length == 0)
            return new Reply(
                "Add a name: <code>/name 1 Desk plug</code>\nor clear it: <code>/name 1 clear</code>",
                new[]
                {
                    new[] { new TgButton("Plugs", "menu:plugs"), new TgButton("Menu", "menu:menu") },
                });
        return new Reply(_host.RenamePlug(selector, name),
            new[] { new[] { new TgButton("Plugs", "menu:plugs"), new TgButton("Menu", "menu:menu") } });
    }

    // -- alert / sessions / rdp ---------------------------------------------- #

    private Reply TestAlert(string arguments)
    {
        var seconds = Clamp(IntValue(arguments, 15), 3, MaxAlertSeconds);
        _host.ShowTestAlert(seconds);
        return new Reply(
            $"Done - the full-screen alert is showing on the PC for {seconds} s.\n" +
            "This is a preview only; nothing will power off.");
    }

    private Reply Rdp(string arguments)
    {
        var arg = arguments.Trim().ToLowerInvariant();
        return arg switch
        {
            "" => new Reply(
                "Send /rdp fix to disconnect RDP sessions AND repair stream helpers in one step " +
                "(apps keep running), or /rdp disconnect to only close the sessions.",
                RdpButtons(new HashSet<string> { "remote", "sessions" })),
            "disconnect" or "off" or "kick" or "close" => Offer("disconnect-rdp", 0, 0),
            "fix" or "fixall" or "repair" => Offer("rdp-fix", 0, 0),
            _ => new Reply("Use /rdp disconnect or /rdp fix.", MenuOnly),
        };
    }

    private static IReadOnlyList<IReadOnlyList<TgButton>> RdpButtons(HashSet<string> perms)
    {
        var rows = new List<IReadOnlyList<TgButton>>();
        if (perms.Contains("remote"))
            rows.Add(new[]
            {
                new TgButton("Disconnect RDP", "menu:rdpdisc"),
                new TgButton("Fix streams", "menu:rdpfix"),
            });
        rows.Add(new[] { new TgButton("Menu", "menu:menu") });
        return rows;
    }

    // -- power confirmations ------------------------------------------------- #

    private Reply Offer(string action, double seconds, long senderId)
    {
        if (action is "shutdown" or "restart" && _host.MonitorState == "countdown")
            return new Reply(
                "A power outage countdown is already running.\nSend /cancel first if you want to stop it.");

        var label = Labels.GetValueOrDefault(action, action);
        var token = Guid.NewGuid().ToString("N")[..6];
        PrunePending();
        _pending[token] = new PendingAction(action, Math.Max(MinDelaySeconds, seconds),
            DateTime.UtcNow.AddSeconds(ConfirmTtlSeconds), senderId);

        var when = seconds > 0 ? $"in {DurationText(seconds)}" : "immediately";
        return new Reply(
            $"Confirm: <b>{label}</b> {when}?\n" +
            "Nothing happens until you tap Yes below. This offer expires in 120 s.",
            new[]
            {
                new[]
                {
                    new TgButton($"Yes, {label}", $"cmd:yes:{token}"),
                    new TgButton("No", $"cmd:no:{token}"),
                },
            });
    }

    private Reply Callback(string raw, long senderId, HashSet<string> perms)
    {
        var parts = raw.Split(':');
        if (parts.Length != 3 || parts[1] is not ("yes" or "no"))
            return new Reply("That button is no longer valid.");
        var token = parts[2];
        if (!_pending.TryGetValue(token, out var pending))
            return new Reply("That confirmation expired. Send the command again.");
        if (pending.Expires < DateTime.UtcNow)
        {
            _pending.Remove(token);
            return new Reply("That confirmation expired. Send the command again.");
        }
        if (pending.SenderId != senderId)
            return new Reply("That confirmation belongs to someone else. Send the command yourself if you want it.");

        _pending.Remove(token);
        if (parts[1] == "no")
            return new Reply("Cancelled - nothing will happen.");

        var right = pending.Action switch
        {
            "disconnect-rdp" or "rdp-fix" or "streamfix" => "remote",
            _ => "power",
        };
        if (!perms.Contains(right))
            return Denied(right);

        return pending.Action switch
        {
            "disconnect-rdp" => new Reply("Done. " + _host.DisconnectRdp(), MenuOnly),
            "rdp-fix" => new Reply("Done. " + _host.DisconnectRdp() + "\n" + _host.RepairStreams(), MenuOnly),
            "streamfix" => new Reply("Done. " + _host.RepairStreams(), MenuOnly),
            _ => new Reply("Done. " + _host.PowerAction(pending.Action, (int)Math.Round(pending.Seconds)), MenuOnly),
        };
    }

    private void PrunePending()
    {
        var now = DateTime.UtcNow;
        foreach (var key in _pending.Where(pair => pair.Value.Expires < now).Select(pair => pair.Key).ToList())
            _pending.Remove(key);
    }

    // -- exec ---------------------------------------------------------------- #

    private Reply ReadOnly(string arguments)
    {
        var arg = arguments.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "on" or "enable" or "true" or "1":
                _host.SetReadOnly(true);
                break;
            case "off" or "disable" or "false" or "0":
                _host.SetReadOnly(false);
                break;
            case "" or "status" or "state":
                break;
            case "toggle":
                _host.SetReadOnly(!_host.ReadOnlyExec);
                break;
            default:
                return new Reply(
                    "Use <code>/readonly on</code>, <code>/readonly off</code> or <code>/readonly status</code>.");
        }

        var state = _host.ReadOnlyExec ? "ON" : "OFF";
        var detail = _host.ReadOnlyExec
            ? "Exec sessions now accept only read-only commands (ipconfig, ping, tasklist, netstat...). " +
              "Menu commands are unaffected."
            : "Exec sessions can run any command again.";
        return new Reply($"Exec read-only mode is <b>{state}</b>. {detail}",
            new[]
            {
                new[]
                {
                    new TgButton("Turn ON", "menu:readonlyon"),
                    new TgButton("Turn OFF", "menu:readonlyoff"),
                },
                new[] { new TgButton("Menu", "menu:menu") },
            });
    }

    private string RunText() =>
        "<b>Exec session</b>\n" +
        "Send <code>/run</code>, then your exec password as a plain message. After that, plain " +
        "messages run as shell commands until you type <code>lock</code> or 10 minutes pass.";

    private const string ExecHelpText =
        "<b>Exec session</b>\n" +
        "Tap the <b>Exec</b> tile (or send <code>/run</code>), then your exec password as a plain " +
        "message. After that, plain messages run as shell commands until you tap <b>Close session</b>, " +
        "type <code>lock</code>, or 10 minutes pass.";

    // -- people -------------------------------------------------------------- #

    private Reply Users(string arguments)
    {
        var telegram = _host.Telegram;
        var parts = arguments.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sub = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";

        if (sub.Length == 0)
        {
            var lines = new List<string> { "<b>People who may use this bot</b>" };
            var owner = Permissions.OwnerId(telegram);
            lines.Add($"{owner}: owner - every right");
            foreach (var (userId, entry) in telegram.Users)
                lines.Add($"{userId}: {Permissions.Summary(Permissions.Normalise(entry))}");
            if (telegram.Users.Count == 0)
                lines.Add("Nobody else yet.");
            lines.Add("\n<code>/users add 123456789 viewer</code> or <code>/users rights</code>.");
            return new Reply(string.Join("\n", lines), MenuOnly);
        }

        if (sub == "rights")
        {
            var lines = new List<string> { "<b>Rights</b>" };
            lines.AddRange(Permissions.Catalog.Select(pair => $"{pair.Key} - {pair.Value}"));
            lines.Add("\nPresets: " + string.Join(", ", Permissions.Presets.Keys));
            return new Reply(string.Join("\n", lines), MenuOnly);
        }

        if (parts.Length < 2 || !long.TryParse(parts[1], out var id))
            return new Reply("Which Telegram id? Example: <code>/users add 123456789 viewer</code>.");

        var key = id.ToString();
        switch (sub)
        {
            case "add":
            {
                var preset = parts.Length > 2 ? parts[2].ToLowerInvariant() : "viewer";
                var rights = Permissions.Presets.TryGetValue(preset, out var set)
                    ? set
                    : Permissions.Presets["viewer"];
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} may now use the bot: {Permissions.Summary(rights)}.", MenuOnly);
            }
            case "allow":
            {
                if (parts.Length < 3)
                    return new Reply("Which right? Example: <code>/users allow 123456789 alarm</code>.");
                var rights = telegram.Users.TryGetValue(key, out var entry)
                    ? Permissions.Normalise(entry)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                rights.UnionWith(Permissions.Normalise(JsonSerializer.SerializeToElement(parts[2])));
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} now has: {Permissions.Summary(rights)}.", MenuOnly);
            }
            case "deny":
            {
                if (!telegram.Users.TryGetValue(key, out var entry))
                    return new Reply($"{key} is not in the list.");
                var rights = Permissions.Normalise(entry);
                rights.ExceptWith(Permissions.Normalise(JsonSerializer.SerializeToElement(
                    parts.Length > 2 ? parts[2] : "")));
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} now has: {Permissions.Summary(rights)}.", MenuOnly);
            }
            case "set":
            {
                var words = parts.Skip(2).ToArray();
                var rights = Permissions.Normalise(JsonSerializer.SerializeToElement(string.Join(",", words)));
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} now has: {Permissions.Summary(rights)}.", MenuOnly);
            }
            case "remove":
            {
                if (!telegram.Users.Remove(key))
                    return new Reply($"{key} is not in the list.");
                _host.SaveConfig();
                return new Reply($"Removed {key} - they can no longer use the bot.", MenuOnly);
            }
            default:
                return new Reply("Use /users, /users add, /users allow, /users deny, /users set, " +
                                 "/users remove or /users rights.");
        }
    }

    // -- helpers ------------------------------------------------------------- #

    /// <summary>Seconds from "90s", "5m", "2h" or a bare number of minutes.</summary>
    public static int ParseDuration(string text, int defaultMinutes)
    {
        var token = (text ?? "").Trim().ToLowerInvariant().Split(' ')[0];
        var match = System.Text.RegularExpressions.Regex.Match(token, @"^(\d+)\s*(s|m|h)?$");
        if (!match.Success)
            return Math.Max(10, defaultMinutes * 60);
        var value = int.Parse(match.Groups[1].Value);
        var unit = match.Groups[2].Value;
        var seconds = unit switch
        {
            "s" => value,
            "h" => value * 3600,
            _ => value * 60,
        };
        return Math.Max(10, seconds);
    }

    public static string DurationText(double seconds)
    {
        var whole = (int)seconds;
        if (whole < 60)
            return $"{whole} s";
        var minutes = whole / 60;
        var rest = whole % 60;
        return rest == 0 ? $"{minutes} min" : $"{minutes} min {rest} s";
    }

    private static int IntValue(string text, int fallback)
    {
        var token = (text ?? "").Trim().Split(' ')[0];
        return int.TryParse(token, out var value) ? value : fallback;
    }

    private static int Clamp(int value, int low, int high) => Math.Max(low, Math.Min(high, value));

    public const string HelpText =
        "<b>UPSGuard - what the bot can do</b>\n" +
        "<i>Tap /menu if you would rather press buttons.</i>\n\n" +
        "<b>Check on it</b>\n" +
        "/status - armed or paused, each plug by name, time left on a countdown\n" +
        "/plugs - every monitored plug with its number and name\n" +
        "/alert - show the full-screen warning now, to test the view on this PC\n" +
        "/users - who may use this bot (name, id and role)\n" +
        "/last - how the PC went down last time, and this run's uptime\n\n" +
        "<b>Change how an outage is handled</b>\n" +
        "/timer on - after an outage, power the PC down (the normal setting)\n" +
        "/timer off - still alert loudly, but never power the PC down\n" +
        "/delay 10m - how long to wait before powering down\n" +
        "/pause - stop watching for power loss entirely\n" +
        "/resume - start watching again\n\n" +
        "<b>Alarm DND (this PC)</b>\n" +
        "/dnd 1h - silence the loud alarm for an hour (Telegram keeps working)\n" +
        "/dnd always - silence it until /dnd off\n" +
        "/dnd off - bring the alarm back\n" +
        "/dnd schedule on|off - use the quiet-hours schedule\n" +
        "/dnd schedule 22:00-07:00 - set those quiet hours\n\n" +
        "<b>Names</b>\n" +
        "/name 1 Desk plug - name plug 1 (see /plugs)\n" +
        "/name 1 clear - remove the name\n\n" +
        "<b>People and rights</b> (owner only)\n" +
        "/users - who may use this bot, and what each person can do\n" +
        "/users add 123456789 - add someone as view-only\n" +
        "/users add 123456789 power - add someone with a preset\n" +
        "/users allow 123456789 alarm - give one more right\n" +
        "/users deny 123456789 alarm - take one back\n" +
        "/users set 123456789 view,alarm - exactly these rights\n" +
        "/users remove 123456789 - remove the person\n" +
        "/users rights - every right explained\n\n" +
        "<b>Remote sessions</b> (for game-streaming hosts)\n" +
        "/sessions - list console and RDP sessions\n" +
        "/rdp disconnect - close active RDP sessions (apps keep running)\n" +
        "/rdp fix - disconnect RDP AND repair stream helpers in one step\n" +
        "/rdpfix - same as /rdp fix\n" +
        "/streamfix - kill stream helpers stuck in the wrong session\n\n" +
        "<b>Audio output</b> (for game-streaming hosts)\n" +
        "/audio - list playback devices and the current default\n" +
        "/audio 2 - make device 2 the default (Console + Multimedia + Comms)\n" +
        "/audio local - switch to the first real speaker\n" +
        "/audio stream - switch back to Steam Streaming Speakers\n\n" +
        "<b>Shell access</b> (password protected, owner only)\n" +
        "/run - open a session: send your exec password, then shell commands\n" +
        "/run admin - same but elevated (only if UPSGuard runs as admin)\n" +
        "/readonly on|off - /run sessions accept only read-only commands\n\n" +
        "<b>Power this PC</b> (each one asks you to confirm first)\n" +
        "/shutdown 5m - power off after 5 minutes\n" +
        "/restart 2m - reboot after 2 minutes\n" +
        "/sleep - suspend now\n" +
        "/hibernate - hibernate now\n" +
        "/cancel - undo a countdown or a scheduled power action\n\n" +
        "<i>Time: 90s, 5m, 2h, or a bare number of minutes (10 = 10 min).</i>";
}
