"""Owner-only remote commands over Telegram.

The Telegram listener already proves who is talking (see `TelegramChannel`), so
by the time anything here runs the message came from the owner's own account.
That matters more than usual: these commands power the machine off.

Destructive commands are two-step. `/shutdown 5` only *offers* the action; the
actual request needs the inline button, which carries a single-use token that
expires after two minutes. A stray keypress, a replayed update or a forwarded
message therefore cannot power the PC off.
"""

from __future__ import annotations

import logging
import re
import secrets
import socket
import time
from dataclasses import dataclass

import paths
import permissions
import quiet
import audio
from notify_channels import escape_html

log = logging.getLogger("upsguard")

CONFIRM_TTL = 120.0
MAX_ALERT_SECONDS = 120
MIN_DELAY_SECONDS = 10

HELP = (
    "<b>UPSGuard - what the bot can do</b>\n"
    "<i>Tap /menu if you would rather press buttons.</i>\n"
    "\n"
    "<b>Check on it</b>\n"
    "/status - armed or paused, each plug by name, time left on a countdown\n"
    "/plugs - every monitored plug with its number and name\n"
    "/alert - show the full-screen warning now, to test the view on this PC\n"
    "/users - who may use this bot (name, id and role)\n"
    "/last - how the PC went down last time, and this run's uptime\n"
    "\n"
    "<b>Change how an outage is handled</b>\n"
    "/timer on - after an outage, power the PC down (the normal setting)\n"
    "/timer off - still alert loudly, but never power the PC down\n"
    "/delay 10m - how long to wait before powering down\n"
    "/pause - stop watching for power loss entirely\n"
    "/resume - start watching again\n"
    "\n"
    "<b>Alarm DND (this PC)</b>\n"
    "/dnd 1h - silence the loud alarm for an hour (Telegram keeps working)\n"
    "/dnd always - silence it until /dnd off\n"
    "/dnd off - bring the alarm back\n"
    "/dnd schedule on|off - use the quiet-hours schedule\n"
    "/dnd schedule 22:00-07:00 - set those quiet hours\n"
    "\n"
    "<b>Names</b>\n"
    "/name 1 Desk plug - name plug 1 (see /plugs)\n"
    "/name 1 clear - remove the name\n"
    "\n"
    "<b>People and rights</b> (owner only)\n"
    "/users - who may use this bot, and what each person can do\n"
    "/users add 123456789 - add someone as view-only\n"
    "/users add 123456789 power - add someone with a preset\n"
    "/users allow 123456789 alarm - give one more right\n"
    "/users deny 123456789 alarm - take one back\n"
    "/users set 123456789 view,alarm - exactly these rights\n"
    "/users remove 123456789 - remove the person\n"
    "/users rights - every right explained\n"
    "\n"
    "<b>Remote sessions</b> (for game-streaming hosts)\n"
    "/sessions - list console and RDP sessions\n"
    "/rdp disconnect - close active RDP sessions (apps keep running)\n"
    "/rdp fix - disconnect RDP AND repair stream helpers in one step\n"
    "/rdpfix - same as /rdp fix (shows in the bot's command menu)\n"
    "/streamfix - kill stream helpers stuck in the wrong session\n"
    "\n"
    "<b>Audio output</b> (for game-streaming hosts)\n"
    "/audio - list playback devices and the current default\n"
    "/audio 2 - make device 2 the default (Console + Multimedia + Comms)\n"
    "/audio local - switch to the first real speaker\n"
    "/audio stream - switch back to Steam Streaming Speakers\n"
    "\n"
    "<b>Shell access</b> (password protected, owner only)\n"
    "/run - open a session: send your exec password, then shell commands\n"
    "/run admin - same but elevated (only if UPSGuard runs as admin)\n"
    "/readonly on|off - /run sessions accept only read-only commands\n"
    "\n"
    "<b>Power this PC</b> (each one asks you to confirm first)\n"
    "/shutdown 5m - power off after 5 minutes\n"
    "/restart 2m - reboot after 2 minutes\n"
    "/sleep - suspend now\n"
    "/hibernate - hibernate now\n"
    "/cancel - undo a countdown or a scheduled power action\n"
    "\n"
    "<i>Time: 90s, 5m, 2h, or a bare number of minutes (10 = 10 min).</i>"
)


def menu_buttons(
    monitor,
    perms: frozenset[str] | None = None,
    exec_state: str = "off",
    owner: bool = False,
) -> list[list[tuple[str, str]]]:
    """Live dashboard, showing only the tiles this person may use.

    ``perms=None`` keeps the old "full menu" behaviour for callers that have no
    rights model (and for the tests).
    """
    allowed = permissions.ALL if perms is None else frozenset(perms)
    timer = "ON" if monitor.timer_enabled else "OFF"
    delay = f"{max(1, int(monitor.delay) // 60)} min"
    dnd = "on" if quiet.active_mode(getattr(monitor, "dnd", {})) else "off"
    if monitor.state == "countdown" and monitor.deadline:
        left = max(0, int(monitor.deadline - time.time()))
        outage = f"Outage: {left // 60}:{left % 60:02d}"
    elif monitor.state == "shutting-down":
        outage = "Outage: NOW"
    else:
        outage = "Outage: clear"
    result = getattr(monitor, "last_probe", None)
    if result is None:
        plugs_state = "Plugs: ?"
    elif result.reachable:
        plugs_state = "Plugs: up"
    else:
        plugs_state = "Plugs: DOWN"
    exec_ro = "ON" if getattr(monitor, "readonly", False) else "OFF"
    exec_label = {"off": "Exec: off", "on": "Exec: ON", "admin": "Exec: ADMIN"}.get(
        exec_state, "Exec: off"
    )

    rows: list[list[tuple[str, str]]] = [
        # Everyone who may use the bot can see these.
        [("Status", "menu:status"), ("Last exit", "menu:last")],
        [(outage, "menu:menu"), (plugs_state, "menu:menu")],
        [("Plugs", "menu:plugs"), ("Help", "menu:help")],
    ]
    if "alert" in allowed:
        rows.append([("Test alert", "menu:alert")])
    if "policy" in allowed:
        rows.append([(f"Timer: {timer}", "menu:timer"), (f"Delay: {delay}", "menu:delay")])
    if "alarm" in allowed:
        rows.append([(f"Alarm DND: {dnd}", "menu:dnd")])
    if owner:
        rows.append([("People", "menu:users")])
    if "sessions" in allowed or "remote" in allowed:
        row: list[tuple[str, str]] = []
        if "sessions" in allowed:
            row.append(("PC sessions", "menu:sessions"))
        if "remote" in allowed:
            row.append(("Disconnect RDP", "menu:rdpdisc"))
            row.append(("Fix streams", "menu:rdpfix"))
        rows.append(row)
    if "audio" in allowed:
        rows.append([("Audio output", "menu:audio")])
    if "exec" in allowed:
        rows.append([(f"Exec RO: {exec_ro}", "menu:readonly"), (exec_label, "exec:toggle")])
    if "policy" in allowed:
        rows.append([("Stop watching", "menu:pause"), ("Resume watching", "menu:resume")])
    if "power" in allowed:
        rows.append([("Shut down", "menu:shutdown"), ("Restart", "menu:restart")])
        rows.append([("Sleep", "menu:sleep"), ("Hibernate", "menu:hibernate")])
        rows.append([("Cancel countdown", "menu:cancel")])
    return rows


# Kept for compatibility with code that asks what a viewer may run; the
# authoritative list is permissions.COMMANDS.
VIEWER_COMMANDS = frozenset(
    name for name, right in permissions.COMMANDS.items() if right == "view"
)
ADMIN_ONLY = permissions.OWNER_ONLY

LABELS = {
    "shutdown": "shut down",
    "restart": "restart",
    "sleep": "sleep",
    "hibernate": "hibernate",
    "disconnect-rdp": "disconnect RDP sessions",
    "rdp-fix": "disconnect RDP and repair stream helpers",
    "streamfix": "repair stream helpers",
}

AUDIO_BUTTONS = [
    [("Local speaker", "menu:audiolocal"), ("Steam stream", "menu:audiosteam")],
    [("Refresh", "menu:audio"), ("Menu", "menu:menu")],
]


def _audio_text(devices: tuple[audio.Device, ...]) -> str:
    """The device list as Telegram HTML, with the current one marked."""
    current = next((device for device in devices if device.current), None)
    lines = ["<b>Audio output</b>"]
    if current is not None:
        lines.append(
            "Current: <b>" + escape_html(current.label or current.name) + "</b>"
        )
    else:
        lines.append("Current: <i>unknown</i>")
    if devices:
        lines.append("")
        for index, device in enumerate(devices, 1):
            label = escape_html(device.label or device.name)
            tag = " <i>(virtual / remote)</i>" if device.virtual else ""
            mark = " &lt;- current" if device.current else ""
            lines.append(f"{index}. {label}{tag}{mark}")
    else:
        lines.append("")
        lines.append("No active playback devices found.")
    lines.append("")
    lines.append(
        "Send <code>/audio N</code> to switch, or <code>/audio local</code> / "
        "<code>/audio stream</code>."
    )
    return "\n".join(lines)


@dataclass
class Reply:
    text: str
    buttons: list[list[tuple[str, str]]] | None = None


class RemoteCommands:
    """Turns an owner's Telegram message into an action on the monitor."""

    def __init__(self, monitor) -> None:
        self.monitor = monitor
        self._pending: dict[str, tuple[str, int, float, object]] = {}
        self._perms: frozenset[str] = permissions.ALL
        self._owner = True
        self._sender_id = None
        self._sender_name = ""
        # Wired to the Telegram channel after start; reports "off"/"on"/"admin".
        self.exec_status = lambda: "off"

    # -- entry points ------------------------------------------------------- #

    def handle(
        self,
        raw: str,
        sender_id=None,
        admin: bool = True,
        sender_name: str = "",
        perms: frozenset[str] | None = None,
        owner: bool | None = None,
    ) -> Reply:
        """Handle a `/command args` message or a `cmd:/menu:/delay:` callback.

        ``perms`` is the sender's set of rights (see permissions.py). When it is
        omitted, ``admin=True`` keeps the old "everything" behaviour, so CLI
        callers and tests do not need to know about rights. ``owner`` gates
        people management and defaults to ``admin``.
        """
        if perms is None:
            self._perms = permissions.ALL if admin else permissions.DEFAULT
            self._owner = bool(admin if owner is None else owner)
        else:
            self._perms = frozenset(perms)
            self._owner = bool(admin if owner is None else owner)
        self._admin = admin
        self._sender_id = sender_id
        self._sender_name = sender_name
        if sender_name and hasattr(self.monitor, "remember_user_name"):
            try:
                self.monitor.remember_user_name(sender_id, sender_name)
            except Exception:  # noqa: BLE001 - a name cache must not break a command
                log.debug("Could not remember the sender's name", exc_info=True)
        raw = (raw or "").strip()
        if raw.startswith("cmd:"):
            return self._callback(raw)
        if raw.startswith("menu:"):
            return self._menu_action(raw.split(":", 1)[1])
        if raw.startswith("delay:"):
            if "policy" not in self._perms:
                return Reply(permissions.denied("policy"))
            return self._set_delay(raw.split(":", 1)[1])

        name, _, arguments = raw.partition(" ")
        command = name.lstrip("/").split("@", 1)[0].strip().lower()
        return self._run_command(command, arguments.strip(), typed=name)

    def _run_command(self, command: str, arguments: str, typed: str = "") -> Reply:
        """Permission check, then the handler. Every entry point ends up here."""
        handler = getattr(self, f"_cmd_{command}", None)
        if handler is None:
            label = typed or ("/" + command)
            return Reply(
                f"Unknown command <code>{escape_html(label[:32])}</code>.\n\n{HELP}"
            )
        if command == "users":
            if not self._owner:
                return Reply(permissions.OWNER_ONLY)
        else:
            required = permissions.COMMANDS.get(command)
            if required and required not in self._perms:
                return Reply(permissions.denied(required))
        try:
            return handler(arguments)
        except Exception as exc:  # noqa: BLE001 - never let a bad command kill the listener
            log.exception("Remote command %s failed", command)
            return Reply(f"/{command} failed: {escape_html(str(exc))}")

    # -- read-only ---------------------------------------------------------- #

    def _cmd_menu(self, _args: str) -> Reply:
        monitor = self.monitor
        result = getattr(monitor, "last_probe", None)
        if monitor.paused:
            watch = "PAUSED - an outage will not power this PC down"
        elif monitor.state == "countdown" and monitor.deadline:
            left = max(0, int(monitor.deadline - time.time()))
            watch = f"POWER OUTAGE - shutting down in {left // 60}:{left % 60:02d}"
        else:
            watch = "armed and watching"
        plugs = (
            "not checked yet"
            if result is None
            else ("all up" if result.reachable else "ALL DOWN")
        )
        timer = (
            f"ON - waits {_duration_text(monitor.delay)}"
            if monitor.timer_enabled
            else "OFF - alerts only, never powers off"
        )
        footer = (
            "Tap an option. Power actions ask for confirmation first."
            if self._perms - permissions.DEFAULT
            else "You have view-only access. Ask the owner for more rights."
        )
        exec_state = {"off": "off", "on": "open (user)", "admin": "open (admin)"}.get(
            self.exec_status(), "off"
        )
        text = (
            f"<b>{escape_html(socket.gethostname())}</b>\n"
            f"Watching: {watch}\n"
            f"Plugs: {plugs}\n"
            f"Auto-shutdown: {timer}\n"
            f"Exec read-only: {'<b>ON</b>' if self._readonly() else 'off'}\n"
            f"Exec session: {exec_state}\n\n"
            f"{footer}"
        )
        return Reply(
            text,
            menu_buttons(self.monitor, self._perms, self.exec_status(), self._owner),
        )

    def _readonly(self) -> bool:
        return bool(getattr(self.monitor, "readonly", False))

    def _menu_action(self, action: str) -> Reply:
        action = (action or "").strip().lower()
        if action == "users":
            if not self._owner:
                return Reply(permissions.OWNER_ONLY)
        else:
            required = permissions.ACTIONS.get(action)
            if required and required not in self._perms:
                return Reply(permissions.denied(required))
        if action == "readonly":
            return self._cmd_readonly("")
        if action == "readonlyon":
            return self._cmd_readonly("on")
        if action == "readonlyoff":
            return self._cmd_readonly("off")
        if action == "exec":
            return Reply(
                "<b>Exec session</b>\n"
                "Tap the <b>Exec</b> tile (or send <code>/run</code>), then your "
                "exec password as a plain message. After that, plain messages "
                "run as shell commands until you tap <b>Close session</b>, type "
                "<code>lock</code>, or 10 minutes pass. The bot wipes its own "
                "messages when the session ends.",
                [[("Menu", "menu:menu")]],
            )
        if action == "timer":
            return self._toggle_timer()
        if action == "delay":
            return self._delay_picker()
        if action == "dnd":
            return self._cmd_dnd("")
        if action == "dnd1h":
            return self._cmd_dnd("1h")
        if action == "dnd4h":
            return self._cmd_dnd("4h")
        if action == "dndalways":
            return self._cmd_dnd("always")
        if action == "dndoff":
            return self._cmd_dnd("off")
        if action == "dndschedule":
            return self._cmd_dnd("schedule toggle")
        if action == "rdpdisc":
            return self._offer("disconnect-rdp", 0)
        if action == "rdpfix":
            return self._cmd_rdp("fix")
        if action == "audio":
            return self._cmd_audio("")
        if action == "audiolocal":
            return self._cmd_audio("local")
        if action == "audiosteam":
            return self._cmd_audio("stream")
        return self._run_command(action, "")

    def _cmd_help(self, _args: str) -> Reply:
        return Reply(HELP, [[("Menu", "menu:menu")]])

    # -- names -------------------------------------------------------------- #

    def _cmd_plugs(self, _args: str) -> Reply:
        entries = self.monitor.plug_entries()
        if not entries:
            return Reply(
                "No plugs are configured yet.\n"
                "Open Settings > Plugs on the PC, or run --discover."
            )
        result = getattr(self.monitor, "last_probe", None)
        states = {
            row.host: ("up" if row.reachable else "<b>DOWN</b>")
            for row in (getattr(result, "results", None) or [])
        }
        lines = ["<b>Monitored plugs</b>"]
        for number, host, label, _mac in entries:
            state = states.get(host, "not checked")
            title = escape_html(label or "unnamed")
            lines.append(f"{number}. <b>{title}</b> - {state}")
            lines.append(f"    <code>{escape_html(host)}</code>")
        if "names" in self._perms:
            lines.append("\nRename with <code>/name 1 Desk plug</code>, or <code>/name 1 clear</code>.")
        return Reply("\n".join(lines), [[("Menu", "menu:menu")]])

    def _cmd_name(self, args: str) -> Reply:
        args = (args or "").strip()
        if not args:
            return self._cmd_plugs("")
        selector, _, name = args.partition(" ")
        if not name.strip():
            return Reply(
                "Add a name: <code>/name 1 Desk plug</code>\n"
                "or clear it: <code>/name 1 clear</code>",
                [[("Plugs", "menu:plugs"), ("Menu", "menu:menu")]],
            )
        ok, message = self.monitor.rename_plug(selector, name.strip())
        del ok  # the message already says whether it worked
        return Reply(message, [[("Plugs", "menu:plugs"), ("Menu", "menu:menu")]])

    USERS_USAGE = (
        "<b>People and rights</b>\n"
        "<code>/users</code> - who may use this bot\n"
        "<code>/users rights</code> - every right explained\n"
        "<code>/users add 123456789</code> - add someone (view-only)\n"
        "<code>/users add 123456789 operator</code> - add with a preset\n"
        "<code>/users allow 123456789 power</code> - add a right\n"
        "<code>/users deny 123456789 power</code> - take one back\n"
        "<code>/users set 123456789 view,alarm</code> - exactly these\n"
        "<code>/users remove 123456789</code> - remove the person\n"
        "\nIds come from the person's Telegram profile; once they message "
        "the bot their name appears here automatically."
    )

    MAX_USERS = 50

    def _cmd_users(self, args: str) -> Reply:
        """Owner-only: list people, or add/remove them and change their rights."""
        arg = (args or "").strip()
        if not arg:
            return self._users_list()
        parts = arg.split()
        verb = parts[0].lower()

        if verb in {"rights", "perms", "permissions", "catalog"}:
            lines = ["<b>Rights you can give</b>"]
            lines.extend(permissions.rows())
            lines.append("\n<b>Presets</b>")
            for name in ("viewer", "operator", "poweruser", "all"):
                lines.append(
                    f"<b>{name}</b> - {permissions.summary(permissions.PRESETS[name])}"
                )
            lines.append(
                "\nExamples:\n"
                "<code>/users add 123456789</code>\n"
                "<code>/users add 123456789 operator</code>\n"
                "<code>/users allow 123456789 alarm</code>\n"
                "<code>/users deny 123456789 power</code>\n"
                "\n<i>The owner account always has every right and cannot be "
                "removed.</i>"
            )
            return Reply("\n".join(lines), [[("People", "menu:users")]])

        if verb in {"help", "?"} or len(parts) < 2:
            return Reply(self.USERS_USAGE)

        verb = {
            "grant": "allow",
            "revoke": "deny",
            "delete": "remove",
            "del": "remove",
        }.get(verb, verb)
        if verb not in {"add", "allow", "deny", "set", "remove"}:
            return Reply(self.USERS_USAGE)

        target = parts[1].strip("<>@,;")
        if not target.isdigit():
            return Reply(
                "A Telegram id is a number, e.g. <code>864105847</code>.\n"
                "Ask the person to send /status to this bot once - their id and "
                "name then show up in <code>/users</code>."
            )
        user_id = int(target)
        if user_id in self.monitor.telegram_owner_ids():
            return Reply("That is the owner account - it always has every right.")

        rows = {row[0]: row for row in self.monitor.telegram_users()}
        existing = rows.get(user_id)
        current = frozenset(existing[2]) if existing else frozenset()

        if verb == "remove":
            if existing is None:
                return Reply(f"<code>{user_id}</code> is not on the list.")
            self.monitor.remove_telegram_user(user_id)
            return Reply(
                f"Removed <code>{user_id}</code>. They can no longer command "
                "the bot.",
                [[("People", "menu:users")]],
            )

        raw_rights = parts[2:]
        if verb in {"allow", "deny"} and not raw_rights:
            return Reply(
                f"Say which right to {verb}: "
                "<code>/users " + verb + " " + str(user_id) + " power</code>"
            )
        bad = permissions.unknown(raw_rights)
        if bad:
            return Reply(
                f"Unknown right{'s' if len(bad) > 1 else ''}: "
                f"<code>{escape_html(', '.join(bad))}</code>.\n"
                "Send <code>/users rights</code> for the list."
            )

        wanted = permissions.normalize(raw_rights)
        if verb == "add":
            if existing is not None:
                return Reply(
                    f"<code>{user_id}</code> is already on the list. Use "
                    f"<code>/users allow {user_id} ...</code> to change rights."
                )
            if len(rows) >= self.MAX_USERS:
                return Reply(f"That is the limit of {self.MAX_USERS} people.")
            final = (wanted or permissions.DEFAULT) | permissions.DEFAULT
        elif verb == "deny":
            final = current - wanted
        elif verb == "set":
            final = (wanted or permissions.DEFAULT) | permissions.DEFAULT
        else:  # allow
            final = (current | wanted) | permissions.DEFAULT

        self.monitor.set_telegram_user(user_id, final)
        action = {
            "add": "Added",
            "allow": "Updated",
            "deny": "Updated",
            "set": "Updated",
        }[verb]
        name = (existing[1] if existing else "") or "that account"
        return Reply(
            f"{action} <b>{escape_html(name)}</b> (<code>{user_id}</code>).\n"
            f"Rights: <b>{escape_html(permissions.summary(final))}</b>\n"
            "Take effect immediately - no restart needed.",
            [[("People", "menu:users")]],
        )

    def _users_list(self) -> Reply:
        rows = self.monitor.telegram_users()
        if not rows:
            return Reply(
                "No Telegram users are configured yet.\n\n" + self.USERS_USAGE
            )
        lines = ["<b>People who may use this bot</b>"]
        for user_id, name, perms, is_owner in rows:
            who = name or "no name yet - they have not messaged the bot"
            rights = "owner - every right" if is_owner else permissions.summary(perms)
            suffix = " (you)" if str(user_id) == str(self._sender_id) else ""
            lines.append(
                f"• <b>{escape_html(who)}</b>{suffix}\n"
                f"   <code>{user_id}</code> - {escape_html(rights)}"
            )
        lines.append(
            "\nChange rights with <code>/users allow|deny|set|add|remove</code>, "
            "or send <code>/users rights</code> for the catalog."
        )
        return Reply("\n".join(lines), [[("People", "menu:users")]])

    # -- alarm DND ---------------------------------------------------------- #

    def _cmd_dnd(self, args: str) -> Reply:
        arg = (args or "").strip()
        lowered = arg.lower()
        buttons = [
            [("Silence 1 hour", "menu:dnd1h"), ("Silence 4 hours", "menu:dnd4h")],
            [("Until I turn it back on", "menu:dndalways"), ("Alarm back on", "menu:dndoff")],
            [("Quiet hours on/off", "menu:dndschedule")],
            [("Menu", "menu:menu")],
        ]

        if not lowered or lowered == "status":
            return Reply(
                "<b>Alarm DND (this PC)</b>\n"
                + self.monitor.dnd_text()
                + "\n\nTelegram alerts are never affected.",
                buttons,
            )

        if lowered in {"off", "unmute", "stop"}:
            return Reply(self.monitor.unmute_alarm() + "\n\n" + self.monitor.dnd_text(), buttons)

        if lowered in {"always", "on"}:
            return Reply(self.monitor.mute_alarm(0) + "\n\n" + self.monitor.dnd_text(), buttons)

        if lowered.startswith("schedule"):
            rest = arg[len("schedule"):].strip()
            if rest.lower() in {"", "toggle"}:
                enabled = not bool(self.monitor.dnd.get("enabled"))
                message = self.monitor.set_dnd_schedule(enabled)
                return Reply(message + "\n\n" + self.monitor.dnd_text(), buttons)
            if rest.lower() in {"on", "off"}:
                message = self.monitor.set_dnd_schedule(rest.lower() == "on")
                return Reply(message + "\n\n" + self.monitor.dnd_text(), buttons)
            match = re.fullmatch(
                r"(\d{1,2}:\d{2})\s*(?:-|to|until)\s*(\d{1,2}:\d{2})",
                rest,
                re.IGNORECASE,
            )
            if match is None:
                return Reply(
                    "Use <code>/dnd schedule 22:00-07:00</code>, "
                    "or <code>/dnd schedule on</code> / <code>off</code>.",
                    buttons,
                )
            start = quiet.parse_hhmm(match.group(1), -1)
            end = quiet.parse_hhmm(match.group(2), -1)
            if start < 0 or end < 0:
                return Reply("Those times are not valid. Use 24-hour HH:MM, e.g. 22:00.", buttons)
            message = self.monitor.set_dnd_window(
                quiet.format_hhmm(start), quiet.format_hhmm(end)
            )
            return Reply(message + "\n\n" + self.monitor.dnd_text(), buttons)

        if lowered.startswith("mode"):
            rest = arg[len("mode"):].strip().lower()
            if rest not in quiet.MODES:
                return Reply(
                    "Use <code>/dnd mode silent</code> (no beep, toast still shows) "
                    "or <code>/dnd mode all</code> (no beep, no toast).",
                    buttons,
                )
            message = self.monitor.set_dnd_mode(rest)
            return Reply(message + "\n\n" + self.monitor.dnd_text(), buttons)

        if lowered.startswith("keep"):
            rest = arg[len("keep"):].strip().lower()
            if rest not in {"on", "off"}:
                return Reply(
                    "Use <code>/dnd keep on</code> to still beep on a real power cut, "
                    "or <code>/dnd keep off</code> for total silence.",
                    buttons,
                )
            message = self.monitor.set_dnd_keep(rest == "on")
            return Reply(message + "\n\n" + self.monitor.dnd_text(), buttons)

        seconds = parse_duration(arg, 60)
        minutes = max(1, round(seconds / 60))
        return Reply(
            self.monitor.mute_alarm(minutes) + "\n\n" + self.monitor.dnd_text(), buttons
        )

    def _cmd_status(self, _args: str) -> Reply:
        monitor = self.monitor
        lines = [
            f"<b>{escape_html(socket.gethostname())}</b> - v{paths.APP_VERSION}"
        ]

        if monitor.paused:
            lines.append("Monitoring: <b>PAUSED</b> - an outage will not shut this PC down")
        elif monitor.state == "countdown" and monitor.deadline:
            left = max(0, int(monitor.deadline - time.time()))
            lines.append(
                f"<b>POWER OUTAGE</b> - shutting down in {left // 60}:{left % 60:02d}"
            )
        elif monitor.state == "shutting-down":
            lines.append("<b>POWERING DOWN NOW</b>")
        else:
            lines.append("Monitoring: <b>armed</b>")

        result = getattr(monitor, "last_probe", None)
        if result is None:
            lines.append("Plugs: not probed yet")
        else:
            lines.append(f"Plugs: {'UP' if result.reachable else '<b>ALL DOWN</b>'}")
            for row in result.describe_lines():
                lines.append(f"  {escape_html(row)}")

        lines.append(f"Grace period: {monitor.delay // 60} min")
        lines.append(
            "Auto-shutdown timer: <b>ON</b>"
            if monitor.timer_enabled
            else "Auto-shutdown timer: <b>OFF</b> (alerts only, the PC stays on)"
        )
        dnd_line = quiet.mute_text()
        if monitor.dnd.get("enabled"):
            dnd_line += f" | {quiet.schedule_text(monitor.dnd)}"
        lines.append(f"Alarm DND: {dnd_line}")
        if monitor.dry_run:
            lines.append("<i>DRY RUN - power actions are simulated</i>")
        return Reply("\n".join(lines), [[("Menu", "menu:menu")]])

    def _cmd_last(self, _args: str) -> Reply:
        return Reply(
            self.monitor.remote_last(),
            [[("Status", "menu:status"), ("Menu", "menu:menu")]],
        )

    # -- the timer switch and its delay ------------------------------------- #

    def _cmd_timer(self, args: str) -> Reply:
        arg = (args or "").strip().lower()
        if arg in {"on", "off"}:
            self.monitor.set_timer(arg == "on")
            return self._timer_reply()
        if arg in {"", "status"}:
            return self._timer_reply()
        return self._timer_reply(
            prefix=(
                f"<code>{escape_html(arg[:16])}</code> is not a timer setting - "
                "use <b>/timer on</b> or <b>/timer off</b>.\n\n"
            )
        )

    def _toggle_timer(self) -> Reply:
        self.monitor.set_timer(not self.monitor.timer_enabled)
        return self._timer_reply()

    def _timer_reply(self, prefix: str = "") -> Reply:
        on = self.monitor.timer_enabled
        if on:
            text = (
                "Done - the auto-shutdown timer is <b>ON</b>.\n"
                f"After an outage it alerts you, waits {_duration_text(self.monitor.delay)}, "
                "then powers the PC down."
            )
            button = ("Turn OFF", "menu:timer")
        else:
            text = (
                "Done - the auto-shutdown timer is <b>OFF</b>.\n"
                "Outages still alert loudly, but this PC will never power itself off."
            )
            button = ("Turn ON", "menu:timer")
        return Reply(
            prefix + text,
            [[button], [("Change delay", "menu:delay")], [("Menu", "menu:menu")]],
        )

    def _cmd_delay(self, args: str) -> Reply:
        if (args or "").strip():
            default = max(1, self.monitor.delay // 60)
            self.monitor.set_delay(_delay(args, default_minutes=default))
            return self._delay_reply()
        return self._delay_picker()

    def _delay_reply(self) -> Reply:
        state = "on" if self.monitor.timer_enabled else "off"
        prefix = ""
        if state == "off":
            prefix = "<i>The timer is off, so this only matters once you turn it back on.</i>\n"
        return Reply(
            f"{prefix}Done - the shutdown delay is now <b>{_duration_text(self.monitor.delay)}</b> "
            f"(timer {state}). It applies from the next outage.",
            [[("Change delay", "menu:delay")], [("Menu", "menu:menu")]],
        )

    def _delay_picker(self) -> Reply:
        rows: list[list[tuple[str, str]]] = []
        row: list[tuple[str, str]] = []
        for minutes in (2, 5, 10, 15, 30, 60):
            row.append((f"{minutes} min", f"delay:{minutes * 60}"))
            if len(row) == 3:
                rows.append(row)
                row = []
        if row:
            rows.append(row)
        rows.append([("Menu", "menu:menu")])
        return Reply(
            f"Shutdown delay is <b>{_duration_text(self.monitor.delay)}</b>. Pick a new one:",
            rows,
        )

    def _set_delay(self, raw_seconds: str) -> Reply:
        self.monitor.set_delay(_int(raw_seconds, self.monitor.delay))
        return self._delay_reply()

    # -- local actions ------------------------------------------------------ #

    def _cmd_alert(self, args: str) -> Reply:
        seconds = _clamp(_int(args, 15), 3, MAX_ALERT_SECONDS)
        self.monitor.show_test_alert(seconds)
        return Reply(
            f"Done - the full-screen alert is showing on the PC for {seconds} s.\n"
            "This is a preview only; nothing will power off."
        )

    def _cmd_pause(self, _args: str) -> Reply:
        self.monitor.pause()
        return Reply(
            "Done - monitoring is paused.\n"
            "This PC will not shut down on power loss until you send /resume."
        )

    def _cmd_resume(self, _args: str) -> Reply:
        self.monitor.resume()
        return Reply("Done - monitoring resumed. Watching the plugs again.")

    def _cmd_cancel(self, _args: str) -> Reply:
        return Reply("Done. " + self.monitor.remote_cancel())

    # -- remote sessions (RDP / streaming host repair) ----------------------- #

    def _cmd_sessions(self, _args: str) -> Reply:
        return Reply(
            self.monitor.remote_sessions(),
            [
                [("Disconnect RDP", "menu:rdpdisc"), ("Fix streams", "menu:rdpfix")],
                [("Menu", "menu:menu")],
            ],
        )

    def _cmd_rdp(self, args: str) -> Reply:
        arg = (args or "").strip().lower()
        if arg in {"disconnect", "off", "kick", "close"}:
            return self._offer("disconnect-rdp", 0)
        if arg in {"fix", "fixall", "repair"}:
            return self._offer("rdp-fix", 0)
        text = self.monitor.remote_sessions()
        return Reply(
            text + "\n\nSend /rdp fix to disconnect RDP sessions AND repair "
            "stream helpers in one step (apps keep running), or "
            "/rdp disconnect to only close the sessions.",
            [
                [("Disconnect RDP", "menu:rdpdisc"), ("Fix streams", "menu:rdpfix")],
                [("Menu", "menu:menu")],
            ],
        )

    def _cmd_streamfix(self, _args: str) -> Reply:
        return self._offer("streamfix", 0)

    def _cmd_rdpfix(self, _args: str) -> Reply:
        return self._offer("rdp-fix", 0)

    # -- audio output (game-streaming hosts) -------------------------------- #

    def _cmd_audio(self, args: str) -> Reply:
        """List playback devices, or switch the default to one of them."""
        arg = (args or "").strip()
        try:
            devices = audio.snapshot()
        except audio.AudioError as exc:
            return Reply(
                f"<b>Audio output</b>\n{escape_html(str(exc))}",
                AUDIO_BUTTONS,
            )
        if not arg or arg.lower() in {"list", "status", "devices", "show"}:
            return Reply(_audio_text(devices), AUDIO_BUTTONS)
        try:
            chosen = audio.resolve(devices, arg)
        except audio.AmbiguousDevice as exc:
            return Reply(
                "<b>More than one device matches</b> "
                f"<code>{escape_html(arg[:40])}</code>.\n\n"
                + _audio_text(exc.matches),
                AUDIO_BUTTONS,
            )
        except audio.AudioError as exc:
            return Reply(
                f"<b>Audio output</b>\n{escape_html(str(exc))}\n\n"
                + _audio_text(devices),
                AUDIO_BUTTONS,
            )
        try:
            roles, after, label = audio.set_default(chosen.id)
        except audio.AudioError as exc:
            return Reply(
                f"<b>Could not switch audio</b>\n{escape_html(str(exc))}",
                AUDIO_BUTTONS,
            )
        name = label or chosen.label or chosen.name
        if roles == 3:
            header = (
                f"<b>Audio switched to {escape_html(name)}</b>\n"
                "All three roles (Console, Multimedia, Communications) now use it."
            )
        elif roles:
            header = (
                f"<b>Only {roles}/3 roles changed</b> for "
                f"{escape_html(name)} - the device may be unavailable."
            )
        else:
            header = (
                f"<b>Could not switch to {escape_html(name)}</b> - "
                "no role changed."
            )
        return Reply(header + "\n\n" + _audio_text(after), AUDIO_BUTTONS)

    # -- read-only mode ------------------------------------------------------ #

    def _cmd_readonly(self, args: str) -> Reply:
        arg = (args or "").strip().lower()
        current = self._readonly()
        if arg in {"on", "enable", "true", "1"}:
            target = True
        elif arg in {"off", "disable", "false", "0"}:
            target = False
        elif arg in {"", "status", "state"}:
            target = None
        elif arg == "toggle":
            target = not current
        else:
            return Reply(
                "Use <code>/readonly on</code>, <code>/readonly off</code> "
                "or <code>/readonly status</code>."
            )
        if target is not None:
            setter = getattr(self.monitor, "set_readonly", None)
            if setter is None:
                return Reply("This UPSGuard build cannot change read-only mode.")
            setter(target)
            current = self._readonly()
        state = "ON" if current else "OFF"
        detail = (
            "Exec sessions now accept only read-only commands (ipconfig, "
            "ping, tasklist, netstat...). Menu commands are unaffected."
            if current
            else "Exec sessions can run any command again."
        )
        return Reply(
            f"Exec read-only mode is <b>{state}</b>. {detail}",
            [
                [
                    ("Turn ON", "menu:readonlyon"),
                    ("Turn OFF", "menu:readonlyoff"),
                ],
                [("Menu", "menu:menu")],
            ],
        )

    # -- shell exec (/run sessions live in the Telegram channel) ------------ #

    def exec_shell(self, command: str) -> str:
        """Run one shell command for an open /run session (already unlocked)."""
        return self.monitor.remote_exec(command)

    # -- power actions ------------------------------------------------------ #

    def _cmd_shutdown(self, args: str) -> Reply:
        return self._offer("shutdown", _delay(args, default_minutes=5))

    def _cmd_restart(self, args: str) -> Reply:
        return self._offer("restart", _delay(args, default_minutes=2))

    def _cmd_sleep(self, _args: str) -> Reply:
        return self._offer("sleep", 0)

    def _cmd_hibernate(self, _args: str) -> Reply:
        return self._offer("hibernate", 0)

    def _offer(self, action: str, seconds: int) -> Reply:
        if self.monitor.state == "countdown" and action in {"shutdown", "restart"}:
            left = max(0, int((self.monitor.deadline or 0) - time.time()))
            return Reply(
                f"A power outage countdown is already running "
                f"({left // 60}:{left % 60:02d} left).\nSend /cancel first if you want to stop it."
            )

        token = secrets.token_hex(3)
        self._pending = {
            key: entry for key, entry in self._pending.items() if entry[2] > time.time()
        }
        self._pending[token] = (
            action,
            seconds,
            time.time() + CONFIRM_TTL,
            self._sender_id,
        )

        label = LABELS.get(action, action)
        when = (
            f"in {_duration_text(seconds)}"
            if seconds
            else "immediately"
        )
        return Reply(
            f"Confirm: <b>{label}</b> {when}?\n"
            "Nothing happens until you tap Yes below. "
            f"This offer expires in {int(CONFIRM_TTL)} s.",
            [[(f"Yes, {label}", f"cmd:yes:{token}"), ("No", f"cmd:no:{token}")]],
        )

    def _callback(self, raw: str) -> Reply:
        parts = raw.split(":")
        if len(parts) != 3 or parts[1] not in {"yes", "no"}:
            return Reply("That button is no longer valid.")
        _, decision, token = parts

        entry = self._pending.get(token)
        if entry is None:
            return Reply("That confirmation expired. Send the command again.")
        action, seconds, expires, initiator = entry
        if time.time() > expires:
            self._pending.pop(token, None)
            return Reply("That confirmation expired. Send the command again.")
        if initiator is not None and str(initiator) != str(self._sender_id):
            return Reply(
                "That confirmation belongs to someone else. "
                "Send the command yourself if you want it."
            )
        if decision == "no":
            self._pending.pop(token, None)
            log.info("Remote %s declined", action)
            return Reply("Cancelled - nothing will happen.")

        required = permissions.ACTIONS.get(action)
        if required and required not in self._perms:
            return Reply(permissions.denied(required))
        self._pending.pop(token, None)

        log.warning("Remote %s confirmed over Telegram (%s)", action, _duration_text(seconds) if seconds else "now")
        if action in {"disconnect-rdp", "rdp-fix", "streamfix"}:
            method = getattr(self.monitor, "remote_" + action.replace("-", "_"), None)
            if method is None:
                return Reply(f"Done. {action} is not supported here.")
            return Reply("Done. " + method())
        return Reply("Done. " + self.monitor.remote_power(action, seconds))


# -- helpers ---------------------------------------------------------------- #


def _int(value: str, default: int) -> int:
    try:
        return int(str(value).strip().split()[0])
    except (ValueError, IndexError):
        return default


def _clamp(value: int, low: int, high: int) -> int:
    return max(low, min(high, value))


def parse_duration(text: str, default_minutes: int = 5) -> int:
    """'90s' -> 90, '5m' -> 300, '2h' -> 7200, '10' -> 600, anything else -> default."""
    raw = (text or "").strip().lower().split(" ")[0]
    match = re.fullmatch(r"(\d+)\s*(s|m|h)?", raw)
    if match is None:
        return max(MIN_DELAY_SECONDS, default_minutes * 60)
    unit = match.group(2) or "m"
    seconds = int(match.group(1)) * {"s": 1, "m": 60, "h": 3600}[unit]
    return max(MIN_DELAY_SECONDS, seconds)


def _delay(args: str, default_minutes: int) -> int:
    """90 -> 90 min, "90s" -> 90 s, "5m" -> 300 s, "2h" -> 7200 s."""
    return parse_duration(args, default_minutes)


def _duration_text(seconds: int) -> str:
    if seconds < 60:
        return f"{seconds} s"
    minutes, rest = divmod(seconds, 60)
    return f"{minutes} min" + (f" {rest} s" if rest else "")
