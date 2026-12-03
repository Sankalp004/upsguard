using System.Text;
using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.History;
using UPSGuard.Core.Notify;
using UPSGuard.Core.Quiet;
using UPSGuard.Core.Updates;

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
    private readonly Dictionary<long, PendingInput> _input = new();

    public CommandRouter(IBotHost host, Log log)
    {
        _host = host;
        _log = log;
    }

    private sealed record PendingAction(
        string Action, double Seconds, DateTime Expires, long SenderId);

    /// <summary>Text the bot is waiting for (a sensor name or a Telegram id).</summary>
    private sealed record PendingInput(string Kind, string Argument, DateTime Expires)
    {
        public bool Expired => Expires < DateTime.UtcNow;
    }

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
        if (text.StartsWith("audio:", StringComparison.Ordinal))
        {
            if (!perms.Contains("audio"))
                return Denied("audio");
            return AudioReply(text["audio:".Length..]);
        }
        if (text.StartsWith("name:", StringComparison.Ordinal))
        {
            if (!perms.Contains("names"))
                return Denied("names");
            return StartRename(senderId, text["name:".Length..]);
        }
        if (text.StartsWith("shut:", StringComparison.Ordinal))
        {
            if (!perms.Contains("power"))
                return Denied("power");
            return Offer("shutdown", Seconds(text["shut:".Length..], 300), senderId);
        }
        if (text.StartsWith("boot:", StringComparison.Ordinal))
        {
            if (!perms.Contains("power"))
                return Denied("power");
            return Offer("restart", Seconds(text["boot:".Length..], 120), senderId);
        }
        if (text.StartsWith("userrm:", StringComparison.Ordinal))
        {
            if (!owner)
                return new Reply("Only the owner can manage people and rights.", MenuOnly);
            return RemovePerson(text["userrm:".Length..]);
        }
        if (text.StartsWith("user:", StringComparison.Ordinal))
        {
            if (!owner)
                return new Reply("Only the owner can manage people and rights.", MenuOnly);
            return PeopleAction(text["user:".Length..], senderId);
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
                "start" => Menu(perms, owner),
                "status" => Status(),
                "plugs" => Plugs(perms),
                "sensors" => Sensors(perms),
                "last" => Last(),
                "history" => HistoryScreen(),
                "update" or "updates" => UpdatesScreen(),
                "menu" => Menu(perms, owner),
                "help" => HelpScreen(),
                "whoami" => WhoAmI(senderId, senderName, perms, owner),
                "timer" => Timer(arguments),
                "delay" => arguments.Length == 0 ? DelayPicker() : SetDelay(arguments),
                "pause" => Pause(),
                "resume" => Resume(),
                "dnd" => Dnd(arguments),
                "name" => Name(arguments, perms),
                "alert" => TestAlert(arguments),
                "sessions" => new Reply(_host.SessionsText(), RdpButtons(perms)),
                "rdp" => Rdp(arguments, senderId, perms),
                "rdpfix" => Offer("rdp-fix", 0, senderId),
                "streamfix" => Offer("streamfix", 0, senderId),
                "audio" => AudioReply(arguments),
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

    private Reply WhoAmI(long senderId, string senderName, HashSet<string> perms, bool owner)
    {
        return new Reply(
            "<b>Your Telegram account</b>\n" +
            $"Name: {Alert.EscapeHtml(senderName.Length > 0 ? senderName : "-")}\n" +
            $"User id: <code>{senderId}</code>\n" +
            $"Access: {(owner ? "owner - every right" : Permissions.Summary(perms))}\n\n" +
            "Give this id to the owner if they need to add you " +
            "(Settings > Alerts > Telegram, or the People page).",
            MenuOnly);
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
            lines.Add($"Sensors: {(group.Reachable ? "UP" : "<b>ALL DOWN</b>")}");
            foreach (var result in group.Results)
                lines.Add("  " + Alert.EscapeHtml(
                    $"{group.NameFor(result)} ({result.Host}) - {(result.Reachable ? "up" : "DOWN")}"));
        }
        else
        {
            lines.Add("Sensors: not probed yet");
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

        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Refresh", "menu:status"), new TgButton("Sensors", "menu:sensors") },
            new[]
            {
                new TgButton("Last exit", "menu:last"),
                new TgButton("History", "menu:history"),
                new TgButton("Back", "menu:home"),
            },
        };
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply Plugs(HashSet<string> perms) => Sensors(perms);

    private Reply Sensors(HashSet<string> perms)
    {
        var entries = _host.PlugEntries();
        if (entries.Count == 0)
            return new Reply(
                "No sensors are configured yet.\nOpen Settings > Sensors on the PC, or run --discover.",
                Nav());

        var group = _host.Snapshot.LastGroup;
        var lines = new List<string> { "<b>Monitored sensors</b>" };
        var rows = new List<IReadOnlyList<TgButton>>();
        foreach (var entry in entries)
        {
            var result = group?.Results.FirstOrDefault(r =>
                string.Equals(r.Host, entry.Host, StringComparison.OrdinalIgnoreCase));
            var state = result is null ? "not checked" : result.Reachable ? "up" : "DOWN";
            lines.Add($"{entry.Number}. <b>{Alert.EscapeHtml(entry.DisplayName)}</b> - {state}");
            lines.Add($"    <code>{Alert.EscapeHtml(entry.Host)}</code>");
            rows.Add(new[]
            {
                new TgButton($"{entry.Number}. {ShortLabel(entry)} ({state})", $"menu:sensor:{entry.Number}"),
            });
        }
        lines.Add("\nTap a sensor for its address, MAC and actions.");

        var actions = new List<TgButton>();
        if (perms.Contains("names"))
            actions.Add(new TgButton("Name a sensor", "menu:rename"));
        actions.Add(new TgButton("Check all now", "menu:check"));
        rows.Add(actions.ToArray());
        rows.Add(new[] { new TgButton("Back", "menu:home"), new TgButton("Menu", "menu:home") });
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply SensorDetail(string raw, HashSet<string> perms)
    {
        var selector = (raw ?? "").Trim();
        var entries = _host.PlugEntries();
        var entry = entries.FirstOrDefault(row =>
            row.Number.ToString() == selector ||
            row.Host.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
            row.Mac.Equals(selector, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return new Reply("That sensor no longer exists.", Nav("sensors"));

        var result = _host.Snapshot.LastGroup?.Results.FirstOrDefault(row =>
            string.Equals(row.Host, entry.Host, StringComparison.OrdinalIgnoreCase));
        var state = result is null ? "not checked yet" : result.Reachable ? "UP" : "DOWN";
        var lines = new List<string>
        {
            $"<b>Sensor {entry.Number} - {Alert.EscapeHtml(entry.DisplayName)}</b>",
            $"Address: <code>{Alert.EscapeHtml(entry.Host)}</code>",
        };
        if (entry.Mac.Length > 0)
            lines.Add($"MAC: <code>{Alert.EscapeHtml(entry.Mac)}</code> (followed across IP changes)");
        else
            lines.Add("MAC: <i>not learned yet</i> - open Settings > Sensors on the PC");
        lines.Add($"State: <b>{state}</b>");
        if (result is { OpenPorts.Count: > 0 })
            lines.Add($"Open ports: {string.Join(", ", result.OpenPorts)}");
        if (result is { ElapsedMs: > 0 })
            lines.Add($"Latency: {result.ElapsedMs} ms");

        var rows = new List<IReadOnlyList<TgButton>>();
        if (perms.Contains("names"))
        {
            rows.Add(new[]
            {
                new TgButton("Name this sensor", $"name:{entry.Number}"),
                new TgButton("Clear name", $"name:{entry.Number}:clear"),
            });
        }
        rows.Add(new[] { new TgButton("Check all now", "menu:check") });
        rows.Add(new[] { new TgButton("Back to sensors", "menu:sensors"), new TgButton("Menu", "menu:home") });
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply CheckNowReply()
    {
        var result = _host.CheckNow();
        return new Reply($"<b>Sensor check</b>\n{Alert.EscapeHtml(result)}", Nav("sensors"));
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
        return new Reply(text.ToString(), Nav());
    }

    private static string Uptime(TimeSpan age)
    {
        if (age.TotalDays >= 1)
            return $"{(int)age.TotalDays}d {age.Hours}h";
        if (age.TotalHours >= 1)
            return $"{(int)age.TotalHours}h {age.Minutes:00}m";
        return $"{Math.Max(0, (int)age.TotalMinutes)}m";
    }

    // -- history and updates ------------------------------------------------- #

    private Reply HistoryScreen()
    {
        var history = _host.History;
        var text = new StringBuilder("<b>Outage history</b>\n");
        if (!history.HasData)
        {
            text.Append(
                "No outages are on record yet. UPSGuard writes one line here each " +
                "time mains power is lost, a sensor goes missing, or you cancel an alarm.\n");
        }
        else
        {
            text.Append($"Outages: <b>{history.Outages}</b>");
            if (history.PartialOutages > 0)
                text.Append($"  ·  partial: <b>{history.PartialOutages}</b>");
            if (history.Cancels > 0)
                text.Append($"  ·  cancelled: <b>{history.Cancels}</b>");
            text.Append('\n');
            text.Append($"Last outage: {Alert.EscapeHtml(history.LastOutageText)}\n");
            text.Append($"Total on battery: {HistoryEntry.FormatDuration(history.TotalOutage)}\n");
            text.Append($"Longest outage: {HistoryEntry.FormatDuration(history.LongestOutage)}\n");
        }

        if (_host.StartedAt is { } started)
            text.Append($"This run: {Uptime(DateTimeOffset.Now - started)}\n");

        var recent = history.Recent;
        if (recent.Count > 0)
        {
            text.Append("\n<b>Recent events</b>\n");
            foreach (var entry in recent)
            {
                var detail = entry.Detail.Replace('\n', ' ').Trim();
                if (detail.Length > 90)
                    detail = detail[..90].TrimEnd() + "...";
                text.Append($"• <b>{Alert.EscapeHtml(entry.Title)}</b> · {entry.At.LocalDateTime:dd MMM HH:mm}");
                if (entry.DurationText.Length > 0)
                    text.Append($" · {entry.DurationText}");
                text.Append('\n');
                if (detail.Length > 0)
                    text.Append($"  <i>{Alert.EscapeHtml(detail)}</i>\n");
            }
        }
        text.Append("\n<i>The journal keeps the last 2000 events on this PC.</i>");

        return new Reply(text.ToString(), new[]
        {
            new[] { new TgButton("Refresh", "menu:history"), new TgButton("Last exit", "menu:last") },
            new[] { new TgButton("Back", "menu:home"), new TgButton("Menu", "menu:home") },
        });
    }

    private Reply UpdatesScreen()
    {
        var update = _host.Updates;
        var text = new StringBuilder("<b>UPSGuard updates</b>\n");
        text.Append($"Installed: <b>v{Alert.EscapeHtml(_host.Version)}</b>\n");

        if (_host.UpdateCheckRunning || update.State == UpdateState.Checking)
            text.Append("Checking the GitHub release page...\n");
        else
            text.Append(Alert.EscapeHtml(update.StatusLine)).Append('\n');

        if (update.CheckedAt != default)
            text.Append($"Last checked {update.CheckedAt.LocalDateTime:dd MMM HH:mm}.\n");

        if (update.Release is { } release && update.IsUpdateAvailable)
        {
            text.Append('\n');
            if (release.Name.Length > 0 && release.Name != release.Tag)
                text.Append($"<b>{Alert.EscapeHtml(release.Name)}</b>\n");
            if (release.PublishedAt is { } published)
                text.Append($"Published {published.LocalDateTime:dd MMM yyyy}.\n");
            if (release.Notes.Length > 0)
                text.Append($"{Alert.EscapeHtml(release.Notes)}\n");
        }

        text.Append(
            "\nUPSGuard never installs an update by itself. Download the new installer " +
            "from the release page and run it over the old version - your config stays.");

        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Check now", "menu:updcheck") },
            new[] { new TgButton("Open release page", "", UpdateChecker.ReleasesUrl) },
        };
        rows.AddRange(Nav());
        return new Reply(text.ToString(), rows);
    }

    private Reply StartUpdateCheck()
    {
        _host.RequestUpdateCheck();
        return UpdatesScreen();
    }

    // -- menu / screens ------------------------------------------------------ #

    private static IReadOnlyList<IReadOnlyList<TgButton>> Nav(string back = "home") => new[]
    {
        new[] { new TgButton("Back", $"menu:{back}"), new TgButton("Menu", "menu:home") },
    };

    private Reply Menu(HashSet<string> perms, bool owner) => Home(perms, owner);

    private Reply Home(HashSet<string> perms, bool owner)
    {
        var snapshot = _host.Snapshot;
        var watch = _host.MonitoringPaused
            ? "PAUSED - an outage will not power this PC down"
            : _host.ShutdownAt is { } at
                ? $"POWER OUTAGE - shutting down in {Math.Max(0, (int)(at - DateTimeOffset.Now).TotalMinutes)}:" +
                  $"{Math.Max(0, (at - DateTimeOffset.Now).Seconds):00}"
                : "armed and watching";
        var sensors = snapshot.LastGroup is null
            ? "not checked yet"
            : snapshot.LastGroup.Reachable ? "all up" : "ALL DOWN";
        var timer = _host.TimerEnabled
            ? $"ON - waits {DurationText(_host.ShutdownDelaySeconds)}"
            : "OFF - alerts only, never powers off";
        var alarm = QuietHours.ActiveMode(_host.Dnd) is null ? "off" : "on";
        var footer = perms.Count > 1
            ? "Tap a category. Power actions ask for confirmation first."
            : "You have view-only access. Ask the owner for more rights.";

        var text =
            $"<b>UPSGuard · {Alert.EscapeHtml(_host.HostName)}</b>\n" +
            $"Watching: {watch}\n" +
            $"Sensors: {sensors}\n" +
            $"Auto-shutdown: {timer}\n" +
            $"Alarm DND: {alarm}\n\n" +
            footer;

        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Status", "menu:status"), new TgButton("Sensors", "menu:sensors") },
        };

        var row = new List<TgButton>();
        if (perms.Contains("policy"))
            row.Add(new TgButton("Outage", "menu:outage"));
        if (perms.Contains("alarm"))
            row.Add(new TgButton("Alarm & DND", "menu:alarm"));
        if (row.Count > 0)
            rows.Add(row.ToArray());

        row = new List<TgButton>();
        if (perms.Contains("sessions") || perms.Contains("remote"))
            row.Add(new TgButton("PC sessions", "menu:sessions"));
        if (perms.Contains("audio"))
            row.Add(new TgButton("Audio", "menu:audio"));
        if (row.Count > 0)
            rows.Add(row.ToArray());

        row = new List<TgButton>();
        if (perms.Contains("exec"))
            row.Add(new TgButton("Shell", "menu:shell"));
        if (owner)
            row.Add(new TgButton("People", "menu:people"));
        if (row.Count > 0)
            rows.Add(row.ToArray());

        row = new List<TgButton>();
        if (perms.Contains("power"))
            row.Add(new TgButton("Power", "menu:power"));
        row.Add(new TgButton("History", "menu:history"));
        row.Add(new TgButton("Help", "menu:help"));
        rows.Add(row.ToArray());

        return new Reply(text, rows);
    }

    private Reply MenuAction(string action, long senderId, HashSet<string> perms, bool owner)
    {
        var key = action.ToLowerInvariant();

        if (key is "users" or "people")
        {
            if (!owner)
                return new Reply("Only the owner can manage people and rights.", Nav());
            return PeoplePage();
        }
        if (key.StartsWith("sensor:", StringComparison.Ordinal))
            return perms.Contains("view")
                ? SensorDetail(key["sensor:".Length..], perms)
                : Denied("view");

        var required = key switch
        {
            "home" or "menu" or "status" or "last" or "sensors" or "plugs" or "check"
                or "help" or "commands" or "whoami" or "rights" or "history"
                or "updates" or "updcheck" => null,
            "outage" or "timer" or "delay" or "pause" or "resume" => "policy",
            "alarm" or "dnd" or "dnd1h" or "dnd4h" or "dndalways" or "dndoff"
                or "dndschedule" or "dndmode" or "dndkeep" or "dndhours" or "dndcustom"
                or "dndw1" or "dndw2" or "dndw3" => "alarm",
            "alert" => "alert",
            "sessions" => "sessions",
            "rdpdisc" or "rdpfix" => "remote",
            "audio" or "audiolocal" or "audiosteam" => "audio",
            "shell" or "exec" or "readonly" or "readonlyon" or "readonlyoff" => "exec",
            "power" or "powershutdown" or "powerrestart" or "shutdown" or "restart"
                or "sleep" or "hibernate" or "cancel" => "power",
            "rename" => "names",
            _ => null,
        };
        if (required is not null && !perms.Contains(required))
            return Denied(required);

        return key switch
        {
            "home" or "menu" => Home(perms, owner),
            "status" => Status(),
            "last" => Last(),
            "history" => HistoryScreen(),
            "updates" => UpdatesScreen(),
            "updcheck" => StartUpdateCheck(),
            "sensors" or "plugs" => Sensors(perms),
            "check" => CheckNowReply(),
            "outage" => Outage(perms),
            "timer" => ToggleTimer(),
            "delay" => DelayPicker(),
            "pause" => Pause(),
            "resume" => Resume(),
            "alarm" or "dnd" => Dnd(""),
            "dnd1h" => Dnd("1h"),
            "dnd4h" => Dnd("4h"),
            "dndalways" => Dnd("always"),
            "dndoff" => Dnd("off"),
            "dndschedule" => Dnd("schedule toggle"),
            "dndmode" => Dnd(_host.Dnd.Mode == QuietHours.ModeSilent
                ? "mode all" : "mode silent"),
            "dndkeep" => Dnd(_host.Dnd.KeepCritical ? "keep off" : "keep on"),
            "dndhours" => QuietHoursScreen(),
            "dndcustom" => StartDndWindow(senderId),
            "dndw1" => ApplyDndWindow("22:00-07:00"),
            "dndw2" => ApplyDndWindow("23:00-08:00"),
            "dndw3" => ApplyDndWindow("00:00-07:00"),
            "sessions" => SessionsScreen(perms),
            "rdpdisc" => Offer("disconnect-rdp", 0, senderId),
            "rdpfix" => Offer("rdp-fix", 0, senderId),
            "audio" => AudioReply(""),
            "audiolocal" => AudioReply("local"),
            "audiosteam" => AudioReply("stream"),
            "shell" => ShellScreen(perms),
            "exec" => new Reply(ExecHelpText, Nav("shell")),
            "readonly" => ReadOnly(""),
            "readonlyon" => ReadOnly("on"),
            "readonlyoff" => ReadOnly("off"),
            "power" => PowerScreen(perms),
            "powershutdown" or "shutdown" => ShutdownPicker("shut"),
            "powerrestart" or "restart" => ShutdownPicker("boot"),
            "sleep" => Offer("sleep", 0, senderId),
            "hibernate" => Offer("hibernate", 0, senderId),
            "cancel" => new Reply("Done. " + _host.RemoteCancel(), Nav("power")),
            "alert" => TestAlert(""),
            "rename" => StartRenamePicker(),
            "help" => HelpScreen(),
            "commands" => new Reply(CommandReference, Nav("help")),
            "rights" => RightsPage(),
            "whoami" => WhoAmI(senderId, "", perms, owner),
            _ => Home(perms, owner),
        };
    }

    // -- timer and delay ----------------------------------------------------- #

    // -- outage handling ----------------------------------------------------- #

    private Reply Outage(HashSet<string> perms)
    {
        var watch = _host.MonitoringPaused
            ? "<b>PAUSED</b> - an outage will not power this PC down"
            : "<b>armed</b> - watching for power loss";
        var timer = _host.TimerEnabled
            ? $"<b>ON</b> - waits {DurationText(_host.ShutdownDelaySeconds)} after an outage"
            : "<b>OFF</b> - alerts only, never powers off";
        var lines = new List<string>
        {
            "<b>Outage handling</b>",
            $"Watching: {watch}",
            $"Auto-shutdown: {timer}",
            "",
            "Tap a setting. Timer and watch changes apply immediately.",
        };
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[]
            {
                new TgButton($"Timer: {(_host.TimerEnabled ? "ON" : "OFF")}", "menu:timer"),
                new TgButton($"Delay: {Math.Max(1, (int)_host.ShutdownDelaySeconds / 60)} min", "menu:delay"),
            },
        };
        rows.Add(_host.MonitoringPaused
            ? new[] { new TgButton("Resume watching", "menu:resume") }
            : new[] { new TgButton("Stop watching", "menu:pause") });
        rows.AddRange(Nav());
        return new Reply(string.Join("\n", lines), rows);
    }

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
            new[]
            {
                new TgButton(_host.TimerEnabled ? "Turn OFF" : "Turn ON", "menu:timer"),
                new TgButton("Change delay", "menu:delay"),
            },
        };
        buttons.AddRange(Nav("outage"));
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
        rows.AddRange(Nav("outage"));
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
            Nav("outage"));
    }

    // -- pause / resume ------------------------------------------------------ #

    private Reply Pause()
    {
        _host.RequestPause();
        return new Reply(
            "Done - monitoring is paused.\n" +
            "This PC will not shut down on power loss until you tap Resume watching.",
            new[]
            {
                new[] { new TgButton("Resume watching", "menu:resume") },
            }.Concat(Nav("outage")).ToArray());
    }

    private Reply Resume()
    {
        _host.RequestResume();
        return new Reply("Done - monitoring resumed. Watching the sensors again.",
            new[]
            {
                new[] { new TgButton("Stop watching", "menu:pause") },
            }.Concat(Nav("outage")).ToArray());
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

    private IReadOnlyList<IReadOnlyList<TgButton>> DndButtons()
    {
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Silence 1 hour", "menu:dnd1h"), new TgButton("Silence 4 hours", "menu:dnd4h") },
            new[] { new TgButton("Until I turn it back on", "menu:dndalways"), new TgButton("Alarm back on", "menu:dndoff") },
            new[]
            {
                new TgButton("Quiet hours on/off", "menu:dndschedule"),
                new TgButton("Quiet-hour presets", "menu:dndhours"),
            },
            new[]
            {
                new TgButton(_host.Dnd.Mode == QuietHours.ModeSilent
                    ? "Silent: toast only" : "Silent: toast + beep off", "menu:dndmode"),
                new TgButton(_host.Dnd.KeepCritical
                    ? "Beep on outage: ON" : "Beep on outage: OFF", "menu:dndkeep"),
            },
        };
        rows.AddRange(Nav("alarm"));
        return rows;
    }

    private Reply QuietHoursScreen()
    {
        var dnd = _host.Dnd;
        var lines = new List<string>
        {
            "<b>Quiet hours</b>",
            dnd.Enabled ? QuietHours.ScheduleText(dnd) : "Quiet hours are <b>off</b>.",
            "",
            "Pick a window, or turn the schedule on and off. The alarm stays silent " +
            "inside the window; Telegram alerts always arrive.",
        };
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[]
            {
                new TgButton("22:00 - 07:00", "menu:dndw1"),
                new TgButton("23:00 - 08:00", "menu:dndw2"),
            },
            new[]
            {
                new TgButton("00:00 - 07:00", "menu:dndw3"),
                new TgButton(dnd.Enabled ? "Turn quiet hours off" : "Turn quiet hours on", "menu:dndschedule"),
            },
            new[] { new TgButton("Type a custom window", "menu:dndcustom") },
        };
        rows.AddRange(Nav("alarm"));
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply StartDndWindow(long senderId)
    {
        _input[senderId] = new PendingInput("dndwindow", "", DateTime.UtcNow.AddMinutes(5));
        return new Reply(
            "Send the quiet-hours window as <code>HH:MM-HH:MM</code>, for example " +
            "<code>22:30-06:30</code>.\n\nThe next message you send will be used.",
            new[]
            {
                new[] { new TgButton("Cancel", "menu:dndhours") },
            });
    }

    private Reply ApplyDndWindow(string value)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            value ?? "",
            @"^(\d{1,2}:\d{2})\s*(?:-|to|until)\s*(\d{1,2}:\d{2})$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
            return new Reply(
                "That is not a window. Use 24-hour times like <code>22:00-07:00</code>.",
                new[] { new[] { new TgButton("Try again", "menu:dndcustom"), new TgButton("Back", "menu:dndhours") } });

        var start = QuietHours.ParseHhmm(match.Groups[1].Value, -1);
        var end = QuietHours.ParseHhmm(match.Groups[2].Value, -1);
        if (start < 0 || end < 0)
            return new Reply(
                "Those times are not valid. Use 24-hour HH:MM, e.g. 22:00.",
                new[] { new[] { new TgButton("Try again", "menu:dndcustom"), new TgButton("Back", "menu:dndhours") } });

        var message = _host.SetDndWindow(QuietHours.FormatHhmm(start), QuietHours.FormatHhmm(end));
        return new Reply(
            $"{message}\n\n{QuietHours.StatusText(_host.Dnd)}",
            DndButtons());
    }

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
                "Add a name: <code>/name 1 Desk plug</code>\nor clear it: <code>/name 1 clear</code>\n\n" +
                "You can also tap <b>Name a sensor</b> in the menu.",
                new[]
                {
                    new[] { new TgButton("Plugs", "menu:plugs"), new TgButton("Menu", "menu:menu") },
                });
        var text = name is "-" or "none" or "clear"
            ? _host.RenamePlug(selector, "clear")
            : _host.RenamePlug(selector, name);
        return new Reply(text, PlugsButtons(perms));
    }

    private Reply StartRenamePicker()
    {
        var entries = _host.PlugEntries();
        if (entries.Count == 0)
            return new Reply(
                "No sensors are configured yet.\nOpen Settings > Sensors on the PC, or run --discover.",
                MenuOnly);
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Cancel", "menu:plugs") },
        };
        foreach (var entry in entries)
            rows.Add(new[]
            {
                new TgButton($"{entry.Number}. {ShortLabel(entry)}", $"name:{entry.Number}"),
            });
        rows.Add(new[] { new TgButton("Menu", "menu:menu") });
        return new Reply("Which sensor do you want to name?", rows);
    }

    private Reply StartRename(long senderId, string raw)
    {
        var selector = (raw ?? "").Trim();
        if (selector.EndsWith(":clear", StringComparison.OrdinalIgnoreCase))
        {
            selector = selector[..^":clear".Length];
            var cleared = _host.RenamePlug(selector, "clear");
            return new Reply(cleared, PlugsButtons(new HashSet<string> { "names" }));
        }

        var entries = _host.PlugEntries();
        var entry = entries.FirstOrDefault(row =>
            row.Number.ToString() == selector ||
            row.Host.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
            row.Mac.Equals(selector, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return new Reply("That sensor no longer exists. Open Sensors from the menu to refresh.",
                MenuOnly);

        _input[senderId] = new PendingInput("rename", entry.Number.ToString(),
            DateTime.UtcNow.AddMinutes(5));
        return new Reply(
            $"Send the new name for sensor {entry.Number} " +
            $"(<code>{Alert.EscapeHtml(entry.Host)}</code>).\n" +
            "One short message - up to 32 characters. The next message you send will be used as the name.",
            new[] { new[] { new TgButton("Cancel", "menu:plugs"), new TgButton("Menu", "menu:menu") } });
    }

    /// <summary>
    /// Plain text the bot asked for (a sensor name or a Telegram id). Returns
    /// null when nothing is pending, so normal commands are unaffected.
    /// </summary>
    public Reply? TryPendingInput(long senderId, string text, HashSet<string> perms, bool owner)
    {
        PruneInput();
        if (!_input.TryGetValue(senderId, out var pending))
            return null;
        if (pending.Expired)
        {
            _input.Remove(senderId);
            return new Reply("That prompt expired. Open the menu and try again.", MenuOnly);
        }

        _input.Remove(senderId);
        var value = (text ?? "").Trim();
        if (value.Length == 0)
            return new Reply("Nothing was sent, so nothing changed.", MenuOnly);

        return pending.Kind switch
        {
            "rename" when perms.Contains("names") => new Reply(
                _host.RenamePlug(pending.Argument, value), PlugsButtons(perms)),
            "rename" => Denied("names"),
            "useradd" when owner => AddPerson(value),
            "useradd" => new Reply("Only the owner can manage people and rights.", MenuOnly),
            "dndwindow" when perms.Contains("alarm") => ApplyDndWindow(value),
            "dndwindow" => Denied("alarm"),
            _ => new Reply("That prompt is no longer valid.", MenuOnly),
        };
    }

    private static string ShortLabel(PlugEntry entry)
    {
        var text = entry.DisplayName.Length > 0 && entry.DisplayName != "unnamed"
            ? entry.DisplayName
            : entry.Host;
        return text.Length > 24 ? text[..24] : text;
    }

    private static IReadOnlyList<IReadOnlyList<TgButton>> PlugsButtons(HashSet<string> perms) =>
        perms.Contains("names")
            ? new[]
            {
                new[] { new TgButton("Name a sensor", "menu:rename"), new TgButton("Menu", "menu:menu") },
            }
            : MenuOnly;

    private void PruneInput()
    {
        foreach (var key in _input.Where(pair => pair.Value.Expired).Select(pair => pair.Key).ToList())
            _input.Remove(key);
    }

    // -- alert / sessions / rdp ---------------------------------------------- #

    private Reply TestAlert(string arguments)
    {
        var seconds = Clamp(IntValue(arguments, 15), 3, MaxAlertSeconds);
        var shown = _host.ShowTestAlert(seconds);
        return new Reply(shown
            ? $"Done - the full-screen alert is showing on the PC for {seconds} s.\n" +
              "This is a preview only; nothing will power off."
            : "Could not show the alert on the PC - UPSGuard is not running in a desktop " +
              "session right now (for example, only the boot monitor is active). " +
              "Sign in on the PC and try again.");
    }

    private Reply Rdp(string arguments, long senderId, HashSet<string> perms)
    {
        var arg = arguments.Trim().ToLowerInvariant();
        return arg switch
        {
            "" => new Reply(
                "Tap a button below. <b>Fix streams</b> disconnects RDP sessions AND repairs " +
                "stream helpers in one step (apps keep running).",
                RdpButtons(perms)),
            "disconnect" or "off" or "kick" or "close" when perms.Contains("remote") =>
                Offer("disconnect-rdp", 0, senderId),
            "fix" or "fixall" or "repair" when perms.Contains("remote") =>
                Offer("rdp-fix", 0, senderId),
            "disconnect" or "off" or "kick" or "close" or "fix" or "fixall" or "repair" =>
                Denied("remote"),
            _ => new Reply("Use /rdp disconnect or /rdp fix, or tap a button.", RdpButtons(perms)),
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
        rows.Add(new[] { new TgButton("PC sessions", "menu:sessions") });
        rows.AddRange(Nav());
        return rows;
    }

    private Reply SessionsScreen(HashSet<string> perms)
    {
        var rows = new List<IReadOnlyList<TgButton>>();
        if (perms.Contains("remote"))
        {
            rows.Add(new[]
            {
                new TgButton("Disconnect RDP", "menu:rdpdisc"),
                new TgButton("Fix streams", "menu:rdpfix"),
            });
        }
        rows.Add(new[] { new TgButton("Refresh", "menu:sessions") });
        rows.AddRange(Nav());
        return new Reply(_host.SessionsText(), rows);
    }

    // -- audio --------------------------------------------------------------- #

    private Reply AudioReply(string token)
    {
        var arg = (token ?? "").Trim();
        var text = arg.Length == 0 ? _host.AudioList() : _host.AudioSwitch(arg);
        return new Reply(text, AudioButtons());
    }

    private IReadOnlyList<IReadOnlyList<TgButton>> AudioButtons()
    {
        var rows = new List<IReadOnlyList<TgButton>>();
        var labels = _host.AudioDeviceLabels();
        var row = new List<TgButton>();
        for (var i = 0; i < labels.Count; i++)
        {
            var label = labels[i];
            var text = $"{i + 1}. {(label.Length > 22 ? label[..22] : label)}";
            row.Add(new TgButton(text, $"audio:{i + 1}"));
            if (row.Count == 2)
            {
                rows.Add(row.ToArray());
                row.Clear();
            }
        }
        if (row.Count > 0)
            rows.Add(row.ToArray());

        rows.Add(new[]
        {
            new TgButton("Local speaker", "menu:audiolocal"),
            new TgButton("Steam stream", "menu:audiosteam"),
        });
        rows.Add(new[] { new TgButton("Refresh", "menu:audio"), new TgButton("Menu", "menu:menu") });
        return rows;
    }

    // -- power --------------------------------------------------------------- #

    private Reply PowerScreen(HashSet<string> perms)
    {
        var lines = new List<string>
        {
            "<b>Power this PC</b>",
            $"Auto-shutdown timer: {(_host.TimerEnabled ? "ON" : "OFF")}",
            $"Shutdown delay: {DurationText(_host.ShutdownDelaySeconds)}",
            "",
            "Each action asks for confirmation first. Nothing happens on one tap.",
        };
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Shut down", "menu:powershutdown"), new TgButton("Restart", "menu:powerrestart") },
            new[] { new TgButton("Sleep", "menu:sleep"), new TgButton("Hibernate", "menu:hibernate") },
            new[] { new TgButton("Cancel countdown", "menu:cancel") },
        };
        rows.AddRange(Nav());
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply ShutdownPicker(string kind)
    {
        var shutdown = kind == "shut";
        var rows = new List<IReadOnlyList<TgButton>>();
        var choices = new[] { 2, 5, 10, 15, 30, 60 };
        for (var i = 0; i < choices.Length; i += 3)
        {
            rows.Add(choices.Skip(i).Take(3)
                .Select(minutes => new TgButton($"{minutes} min", $"{kind}:{minutes * 60}"))
                .ToArray());
        }
        rows.Add(new[]
        {
            new TgButton("Now", $"{kind}:0"),
            new TgButton("Back", "menu:power"),
        });
        return new Reply(
            shutdown
                ? "When should the PC shut down?"
                : "When should the PC restart?",
            rows);
    }

    // -- power confirmations ------------------------------------------------- #

    private Reply Offer(string action, double seconds, long senderId)
    {
        if (action is "shutdown" or "restart" && _host.MonitorState == "countdown")
            return new Reply(
                "A power outage countdown is already running.\nSend /cancel first if you want to stop it.");

        var label = Labels.GetValueOrDefault(action, action);
        var token = Guid.NewGuid().ToString("N")[..10];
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
            "disconnect-rdp" => new Reply("Done. " + _host.DisconnectRdp(), Nav("sessions")),
            "rdp-fix" => new Reply("Done. " + _host.DisconnectRdp() + "\n" + _host.RepairStreams(), Nav("sessions")),
            "streamfix" => new Reply("Done. " + _host.RepairStreams(), Nav("sessions")),
            _ => new Reply("Done. " + _host.PowerAction(pending.Action, (int)Math.Round(pending.Seconds)),
                Nav("power")),
        };
    }

    private void PrunePending()
    {
        var now = DateTime.UtcNow;
        foreach (var key in _pending.Where(pair => pair.Value.Expires < now).Select(pair => pair.Key).ToList())
            _pending.Remove(key);
    }

    // -- exec ---------------------------------------------------------------- #

    private Reply ShellScreen(HashSet<string> perms)
    {
        var lines = new List<string>
        {
            "<b>Shell access</b>",
            $"Read-only mode: {(_host.ReadOnlyExec ? "<b>ON</b>" : "off")}",
            "",
            "Open a session, then send your exec password as the next message. " +
            "The password message is deleted as soon as it is read, and the whole " +
            "conversation is wiped when the session closes.",
        };
        if (!_host.IsElevated)
            lines.Add("\n<i>UPSGuard is not running as admin right now, so elevated sessions are unavailable.</i>");

        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Open session", "exec:open") },
        };
        if (_host.IsElevated)
            rows.Add(new[] { new TgButton("Open elevated session", "exec:openadmin") });
        rows.Add(new[]
        {
            new TgButton(_host.ReadOnlyExec ? "Read-only: ON" : "Read-only: OFF", "menu:readonly"),
        });
        rows.AddRange(Nav());
        return new Reply(string.Join("\n", lines), rows);
    }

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
                    new[] { new TgButton("Back to shell", "menu:shell") },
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
            return PeoplePage();

        if (sub == "rights")
            return RightsPage();

        if (parts.Length < 2 || !long.TryParse(parts[1], out var id))
            return new Reply("Which Telegram id? Example: <code>/users add 123456789 viewer</code>.");

        var key = id.ToString();
        switch (sub)
        {
            case "add":
            {
                var preset = parts.Length > 2 ? parts[2].ToLowerInvariant() : "viewer";
                var rights = Permissions.Presets.TryGetValue(preset, out var set)
                    ? new HashSet<string>(set, StringComparer.OrdinalIgnoreCase)
                    : Permissions.Presets["viewer"];
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} may now use the bot: {Permissions.Summary(rights)}.",
                    new[] { new[] { new TgButton("Back to people", "menu:users") } });
            }
            case "allow":
            {
                if (parts.Length < 3)
                    return new Reply("Which right? Example: <code>/users allow 123456789 alarm</code>.");
                var rights = telegram.Users.TryGetValue(key, out var entry)
                    ? Permissions.Normalise(entry)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                rights.UnionWith(Permissions.Normalise(JsonSerializer.SerializeToElement(
                    string.Join(",", parts.Skip(2)))));
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} now has: {Permissions.Summary(rights)}.",
                    new[] { new[] { new TgButton("Edit person", $"user:{key}") } });
            }
            case "deny":
            {
                if (parts.Length < 3)
                    return new Reply("Which right? Example: <code>/users deny 123456789 alarm</code>.");
                if (!telegram.Users.TryGetValue(key, out var entry))
                    return new Reply($"{key} is not in the list.");
                var rights = Permissions.Normalise(entry);
                var removed = Permissions.Normalise(JsonSerializer.SerializeToElement(
                    string.Join(",", parts.Skip(2))));
                if (removed.Contains("view") && rights.Contains("view") && rights.Count == 1)
                    return new Reply(
                        "Every person needs the view right. Remove the person instead if they " +
                        "should lose all access.");
                rights.ExceptWith(removed);
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} now has: {Permissions.Summary(rights)}.",
                    new[] { new[] { new TgButton("Edit person", $"user:{key}") } });
            }
            case "set":
            {
                var words = parts.Skip(2).ToArray();
                var rights = Permissions.Normalise(JsonSerializer.SerializeToElement(string.Join(",", words)));
                telegram.Users[key] = JsonSerializer.SerializeToElement(rights.ToArray());
                _host.SaveConfig();
                return new Reply($"{key} now has: {Permissions.Summary(rights)}.",
                    new[] { new[] { new TgButton("Edit person", $"user:{key}") } });
            }
            case "remove":
            {
                if (!telegram.Users.Remove(key))
                    return new Reply($"{key} is not in the list.");
                _host.SaveConfig();
                return new Reply($"Removed {key} - they can no longer use the bot.",
                    new[] { new[] { new TgButton("Back to people", "menu:users") } });
            }
            default:
                return new Reply("Use /users, /users add, /users allow, /users deny, /users set, " +
                                 "/users remove or /users rights.");
        }
    }

    private Reply PeoplePage(string note = "")
    {
        var telegram = _host.Telegram;
        var owner = Permissions.OwnerId(telegram);
        var lines = new List<string> { "<b>People who may use this bot</b>" };
        if (note.Length > 0)
            lines.Add(note);
        lines.Add($"{owner}: owner - every right");
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Add person", "user:add") },
        };
        foreach (var (userId, entry) in telegram.Users)
        {
            var rights = Permissions.Normalise(entry);
            lines.Add($"{userId}: {Permissions.Summary(rights)}");
            var label = rights.Count > 0
                ? $"{userId} - {string.Join(",", rights.OrderBy(right => right))}"
                : $"{userId} - no rights";
            rows.Add(new[]
            {
                new TgButton(label.Length > 60 ? label[..60] : label, $"user:{userId}"),
            });
        }
        if (telegram.Users.Count == 0)
            lines.Add("Nobody else yet.");
        lines.Add("\nTap a person to toggle their rights. Changes apply immediately.");

        rows.Add(new[]
        {
            new TgButton("My Telegram id", "menu:whoami"),
            new TgButton("What rights mean", "menu:rights"),
        });
        rows.Add(new[] { new TgButton("Menu", "menu:menu") });
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply PeopleAction(string raw, long senderId)
    {
        var telegram = _host.Telegram;
        var parts = raw.Split(':', 3);
        var head = parts.Length > 0 ? parts[0].Trim() : "";

        if (head.Equals("add", StringComparison.OrdinalIgnoreCase))
        {
            _input[senderId] = new PendingInput("useradd", "", DateTime.UtcNow.AddMinutes(5));
            return new Reply(
                "Send the person's numeric Telegram id (they can get it with /whoami in this bot).\n" +
                "Example: <code>123456789</code>.\n\n" +
                "They start with view-only access; you can give more rights by tapping them afterwards.",
                new[] { new[] { new TgButton("Cancel", "menu:users") } });
        }
        if (head.Equals("rm", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
            return RemovePerson(parts[1]);

        var id = head;
        if (!long.TryParse(id, out _) || !telegram.Users.ContainsKey(id))
            return new Reply("That person is no longer in the list.", new[]
            {
                new[] { new TgButton("Back to people", "menu:users") },
            });

        if (parts.Length >= 3)
            return ToggleRight(id, parts[2]);
        return UserEditor(id, "");
    }

    private Reply UserEditor(string id, string note)
    {
        var telegram = _host.Telegram;
        if (!telegram.Users.TryGetValue(id, out var entry))
            return new Reply("That person is no longer in the list.",
                new[] { new[] { new TgButton("Back to people", "menu:users") } });

        var rights = Permissions.Normalise(entry);
        var lines = new List<string>
        {
            $"<b>Person {id}</b>",
            $"Rights: {Permissions.Summary(rights)}",
        };
        if (note.Length > 0)
            lines.Add("");
        if (note.Length > 0)
            lines.Add(note);
        lines.Add("");
        lines.Add("Tap a right to turn it on or off. Changes save immediately.");

        var rows = new List<IReadOnlyList<TgButton>>();
        foreach (var right in Permissions.Catalog.Keys)
        {
            var mark = rights.Contains(right) ? "✓ " : "· ";
            rows.Add(new[]
            {
                new TgButton($"{mark}{right} - {Permissions.Catalog[right]}", $"user:{id}:{right}"),
            });
        }
        rows.Add(new[]
        {
            new TgButton("Remove this person", $"userrm:{id}"),
            new TgButton("Back to people", "menu:users"),
        });
        rows.Add(new[] { new TgButton("Menu", "menu:menu") });
        return new Reply(string.Join("\n", lines), rows);
    }

    private Reply ToggleRight(string id, string right)
    {
        var telegram = _host.Telegram;
        if (!telegram.Users.TryGetValue(id, out var entry))
            return new Reply("That person is no longer in the list.");

        var canonical = Permissions.Catalog.ContainsKey(right) ? right
            : Permissions.Aliases.TryGetValue(right, out var alias) ? alias
            : "";
        if (canonical.Length == 0)
            return UserEditor(id, "That is not a right.");

        var rights = Permissions.Normalise(entry);
        string note;
        if (rights.Contains(canonical))
        {
            if (canonical.Equals("view", StringComparison.OrdinalIgnoreCase) && rights.Count == 1)
                return UserEditor(id, "Every person needs view. Remove the person instead.");
            rights.Remove(canonical);
            note = $"Turned off {canonical}.";
        }
        else
        {
            rights.Add(canonical);
            note = $"Turned on {canonical}.";
        }

        telegram.Users[id] = JsonSerializer.SerializeToElement(rights.ToArray());
        _host.SaveConfig();
        return UserEditor(id, note);
    }

    private Reply RemovePerson(string id)
    {
        var telegram = _host.Telegram;
        if (!telegram.Users.Remove(id))
            return new Reply("That person is already gone.", new[]
            {
                new[] { new TgButton("Back to people", "menu:users") },
            });
        _host.SaveConfig();
        return PeoplePage($"Removed <code>{id}</code>.");
    }

    private Reply AddPerson(string value)
    {
        var raw = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!long.TryParse(raw, out var id) || id <= 0)
            return new Reply(
                "That is not a numeric Telegram id. Ask the person to send /whoami to this bot, " +
                "then send just the number.",
                new[] { new[] { new TgButton("Back to people", "menu:users") } });

        var telegram = _host.Telegram;
        if (Permissions.OwnerId(telegram) == id)
            return PeoplePage("That id belongs to the owner - no change needed.");

        telegram.Users[id.ToString()] = JsonSerializer.SerializeToElement(new[] { "view" });
        _host.SaveConfig();
        return PeoplePage($"Added <code>{id}</code> with view-only access.");
    }

    private Reply RightsPage()
    {
        var lines = new List<string> { "<b>Rights</b>" };
        lines.AddRange(Permissions.Catalog.Select(pair => $"{pair.Key} - {pair.Value}"));
        lines.Add("\nPresets: " + string.Join(", ", Permissions.Presets.Keys));
        lines.Add("\nTap a person on the People page to toggle these.");
        return new Reply(string.Join("\n", lines), new[]
        {
            new[] { new TgButton("Back to people", "menu:users") },
        });
    }

    // -- helpers ------------------------------------------------------------- #

    /// <summary>Seconds from "90s", "5m", "2h" or a bare number of minutes.</summary>
    public static int ParseDuration(string text, int defaultMinutes)
    {
        var fallback = (int)Math.Clamp((long)Math.Max(0, defaultMinutes) * 60L, 10L, 604_800L);
        var token = (text ?? "").Trim().ToLowerInvariant().Split(' ')[0];
        var match = System.Text.RegularExpressions.Regex.Match(token, @"^(\d+)\s*(s|m|h)?$");
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var value))
            return fallback;

        var unit = match.Groups[2].Value;
        var seconds = unit switch
        {
            "s" => value,
            "h" => value * 3600L,
            _ => value * 60L,
        };
        // Keep a typo such as /shutdown 999999999h from overflowing or scheduling
        // an action weeks away.
        return (int)Math.Clamp(seconds, 10L, 604_800L);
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

    private static int Seconds(string raw, int fallback) =>
        int.TryParse((raw ?? "").Trim(), out var value) ? Math.Max(10, value) : fallback;

    private static int Clamp(int value, int low, int high) => Math.Max(low, Math.Min(high, value));

    private Reply HelpScreen()
    {
        var rows = new List<IReadOnlyList<TgButton>>
        {
            new[] { new TgButton("Command list", "menu:commands"), new TgButton("My Telegram id", "menu:whoami") },
            new[] { new TgButton("History", "menu:history"), new TgButton("Updates", "menu:updates") },
            new[] { new TgButton("Test alert", "menu:alert") },
        };
        rows.AddRange(Nav());
        return new Reply(
            "<b>Help</b>\n" +
            "Everything is a button here - you never have to type a command. " +
            "Every screen has <b>Back</b> and <b>Menu</b>.\n\n" +
            "Power actions always ask you to confirm first.\n" +
            "Typed commands still work if you prefer them.",
            rows);
    }

    public const string CommandReference =
        "<b>Typed commands</b> (optional - the buttons do all of this)\n\n" +
        "/start or /menu - open the button menu\n" +
        "/status - state, sensors and countdown\n" +
        "/plugs - every monitored sensor\n" +
        "/last - how the PC went down last time\n" +
        "/history - outages, restores and cancellations\n" +
        "/update - current version and the latest release\n" +
        "/whoami - your Telegram id and rights\n" +
        "/timer on|off - auto-shutdown after an outage\n" +
        "/delay 10m - wait before powering down\n" +
        "/pause and /resume - stop or restart watching\n" +
        "/dnd 1h, /dnd always, /dnd off - silence the PC alarm\n" +
        "/dnd schedule 22:00-07:00 - recurring quiet hours\n" +
        "/name 1 Desk plug - rename a sensor\n" +
        "/alert - preview the full-screen warning\n" +
        "/sessions, /rdp disconnect, /rdp fix, /streamfix\n" +
        "/audio, /audio 2, /audio local, /audio stream\n" +
        "/users ... - people and rights (owner only)\n" +
        "/shutdown 5m, /restart 2m, /sleep, /hibernate\n" +
        "/cancel - undo a countdown\n" +
        "/run - open a shell session\n" +
        "/readonly on|off - restrict shell sessions";

    public const string HelpText =
        "<b>UPSGuard - what the bot can do</b>\n" +
        "<i>Tap /menu if you would rather press buttons.</i>\n\n" +
        "<b>Check on it</b>\n" +
        "/status - armed or paused, each plug by name, time left on a countdown\n" +
        "/plugs - every monitored plug with its number and name\n" +
        "/alert - show the full-screen warning now, to test the view on this PC\n" +
        "/users - who may use this bot (name, id and role)\n" +
        "/last - how the PC went down last time, and this run's uptime\n" +
        "/history - outage count, time on battery and recent events\n" +
        "/update - installed version and the latest GitHub release\n\n" +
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
