#!/usr/bin/env python3
"""UPSGuard - detect a mains outage through a smart plug and shut down safely.

The smart plug (e.g. Tapo P110) is powered from raw wall AC, while this PC runs
on a UPS. When the mains fails the plug goes dark and disappears from the LAN,
so "plug unreachable for a while" means "we are on battery". UPSGuard then warns
the user, waits a configurable grace period, and powers the PC down cleanly.

Standard library only - no packages to install.
"""

from __future__ import annotations

import argparse
import json
import logging
import socket
import sys
import threading
import time
from datetime import datetime, timedelta
from logging.handlers import RotatingFileHandler
from pathlib import Path

import actions
import changelog
import desktop_alert
import notify_channels
import paths
import permissions
import probe
import quiet
import remote_commands
import session_end

APP_NAME = "UPSGuard"
BASE_DIR = paths.RESOURCE_DIR
RUNTIME_DIR = paths.RUNTIME_DIR
STATE_FILE = paths.STATE_FILE
CANCEL_FILE = paths.CANCEL_FILE
PAUSED_FILE = paths.PAUSED_FILE
CONFIG_FILE = paths.CONFIG_FILE

STATE_ONLINE = "online"
STATE_COUNTDOWN = "countdown"
STATE_ALERT = "alert"
STATE_SHUTTING_DOWN = "shutting-down"

# How long the farewell may take during a Windows-initiated shutdown. Windows
# gives an app about five seconds to answer WM_QUERYENDSESSION, so this stays
# well inside that: normal sends finish in well under a second.
FAREWELL_BUDGET = 3.0

DEFAULTS: dict = {
    "plug": {
        "host": "",
        "extra_hosts": [],
        # Names are keyed by MAC ("60:15:6f:..."), so a new DHCP address keeps
        # its name. Address keys still work for older configs.
        "labels": {},
        # Learned host -> MAC, used to recognise a plug that changed address.
        "macs": {},
        "ports": [80, 443],
        "mac": None,
        "ping_enabled": True,
        "timeout_seconds": 1.5,
    },
    "detection": {
        "poll_interval_seconds": 10,
        "failure_threshold": 3,
        "confirm_recheck_seconds": 8,
        "reference_hosts": [],
        "network_down_policy": "shutdown",
        # A router reboot takes the plugs, the gateway and the internet down at
        # the same time, which looks exactly like a power cut. When the whole
        # LAN is down, wait this long before starting the countdown; a reboot
        # usually recovers first. A real outage still shuts the PC down, just a
        # little later. 0 = start the countdown immediately.
        "lan_down_grace_seconds": 120,
        # After the owner cancels an outage, do not re-alarm for this long while
        # the plugs stay unreachable (otherwise a still-down router re-arms the
        # countdown ~30 s later). A real outage still shuts down once it ends.
        # 0 = re-arm immediately, the old behaviour.
        "cancel_snooze_seconds": 300,
        # If one plug stays unreachable while another still answers, monitoring
        # keeps running on the remaining device but coverage is reduced (a dead
        # circuit, a plug switched off, or a WiFi dropout). Warn once after this
        # long. 0 = never warn.
        "partial_alert_seconds": 600,
        # Game-streaming hosts break when someone RDPs into the PC: helpers can
        # spawn inside the RDP session and lose their pipe to the console.
        # When true, UPSGuard sends one info alert each time an RDP session
        # connects, with pointers to /sessions, /rdp disconnect and /streamfix.
        "rdp_session_alerts": True,
    },
    "shutdown": {
        "mode": "shutdown",
        "delay_seconds": 600,
        "final_grace_seconds": 30,
        "cancel_on_restore": True,
        "force": False,
        "comment": "Mains power lost - UPSGuard is shutting this PC down.",
        "pre_shutdown_commands": [],
    },
    "notify": {
        "enabled": True,
        "beep_seconds": 5,
        "repeat_every_seconds": 180,
        "desktop_overlay": True,
        "announce_startup": True,
        "announce_shutdown": True,
        # Also report shutdowns/restarts/logoffs that Windows started (Start
        # menu, updates, another app's `shutdown.exe`), not only ours.
        "announce_session_end": True,
        # Do-not-disturb for the loud local alarm. Telegram is unaffected.
        "dnd": {
            "enabled": False,
            "start": "22:00",
            "end": "07:00",
            "days": [],
            "mode": "silent",
            "keep_critical": False,
        },
        "timeout_seconds": 8,
        "retries": 3,
        # When true the Telegram bot only answers read-only commands - a
        # worry-free mode so a stray message cannot power the PC off.
        "readonly": False,
        "channels": {
            "telegram": {
                "enabled": False,
                "bot_token": "",
                "chat_id": "",
                "owner_id": "",
                "allow_cancel": True,
                # Per-person rights: {"123456789": ["view", "power"]}. Only the
                # owner (chat_id/owner_id) may change these; see permissions.py.
                "users": {},
                # Older configs: allowed_users (view-only), admins (everything).
                # Still honoured, and folded into "users" when Settings saves.
                "allowed_users": [],
                "admins": [],
                # Cached display names: {"864105847": "Ada (@ada)"}.
                "names": {},
                # Second factor for /run <password> <cmd>: empty = /run disabled.
                "exec_password": "",
                # Second password for "/run admin" (elevated exec). Only works
                # when UPSGuard itself runs elevated; empty = admin exec off.
                "exec_admin_password": "",
            },
            "ntfy": {"enabled": False, "server": "https://ntfy.sh", "topic": "", "priority": 5},
            "webhook": {"enabled": False, "url": "", "format": "discord"},
            "email": {
                "enabled": False,
                "host": "",
                "port": 587,
                "starttls": True,
                "username": "",
                "password": "",
                "from": "",
                "to": "",
            },
        },
    },
    "logging": {"dir": "logs", "level": "INFO"},
    "dry_run": False,
}

log = logging.getLogger("upsguard")


# --------------------------------------------------------------------------- #
# Support code
# --------------------------------------------------------------------------- #


def deep_merge(base: dict, override: dict) -> dict:
    merged = dict(base)
    for key, value in (override or {}).items():
        if isinstance(value, dict) and isinstance(merged.get(key), dict):
            merged[key] = deep_merge(merged[key], value)
        else:
            merged[key] = value
    return merged


def load_config(path: Path) -> dict:
    if not path.exists():
        raise SystemExit(
            f"Config not found: {path}\n"
            f"Set plug.host in config.json (find it with --discover)."
        )
    try:
        raw = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as exc:
        raise SystemExit(f"Config {path} is not valid JSON: {exc}") from exc
    raw = raw if isinstance(raw, dict) else {}
    merged = deep_merge(DEFAULTS, raw)

    # Older configs predate remote channels / multi-sensor support. Fill the new
    # sections in place so the user can see (and edit) them.
    if "telegram" not in ((raw.get("notify") or {}).get("channels") or {}):
        try:
            path.write_text(json.dumps(merged, indent=2) + "\n", encoding="utf-8")
            log.info("Config upgraded with remote-notification defaults: %s", path)
        except OSError as exc:
            log.warning("Could not upgrade config %s: %s", path, exc)
    return merged


def setup_logging(config: dict, echo: bool = True) -> None:
    log_dir = paths.DATA_DIR / config["logging"]["dir"]
    log_dir.mkdir(parents=True, exist_ok=True)
    level = getattr(logging, str(config["logging"]["level"]).upper(), logging.INFO)

    log.setLevel(level)
    log.handlers.clear()
    log.propagate = False
    fmt = logging.Formatter("%(asctime)s %(levelname)-7s %(message)s", "%Y-%m-%d %H:%M:%S")

    file_handler = RotatingFileHandler(
        log_dir / "upsguard.log", maxBytes=1_000_000, backupCount=5, encoding="utf-8"
    )
    file_handler.setFormatter(fmt)
    log.addHandler(file_handler)

    if echo and sys.stdout is not None:
        console = logging.StreamHandler(sys.stdout)
        console.setFormatter(fmt)
        log.addHandler(console)


def _same_telegram_id(value, user_id) -> bool:
    """Compare config entries like 123, "123" or " @123 " with an int id."""
    try:
        return int(str(value).strip().lstrip("@,")) == int(user_id)
    except (TypeError, ValueError):
        return False


def shutdown_delay_text(seconds: int) -> str:
    minutes, secs = divmod(max(0, int(seconds)), 60)
    if minutes and secs:
        return f"{minutes} min {secs} s"
    if minutes:
        return f"{minutes} min"
    return f"{secs} s"


def uptime_text(seconds: float) -> str:
    """Compact "how long" for /last: 7m, 3h 08m, 2d 5h."""
    total = max(0, int(seconds))
    days, rest = divmod(total, 86400)
    hours, rest = divmod(rest, 3600)
    minutes = rest // 60
    if days:
        return f"{days}d {hours}h"
    if hours:
        return f"{hours}h {minutes:02d}m"
    return f"{minutes}m"


class Monitor:
    """Poll the plug and drive the online -> countdown -> shutdown state machine."""

    def __init__(self, config: dict, simulate: bool = False, dry_run: bool | None = None) -> None:
        self.config = config
        self.simulate = simulate
        self.dry_run = config.get("dry_run", False) if dry_run is None else dry_run
        self.state = STATE_ONLINE
        self.failures = 0
        self.deadline: float | None = None
        self.started_at: float | None = None
        self.last_notice = 0.0
        self.last_heartbeat = 0.0
        self.shutdown_attempts = 0
        self._last_follow = 0.0

        self.interval = max(2.0, float(config["detection"]["poll_interval_seconds"]))
        self.threshold = max(1, int(config["detection"]["failure_threshold"]))
        self.confirm_wait = max(0.0, float(config["detection"]["confirm_recheck_seconds"]))
        self.lan_grace = max(
            0.0, float(config["detection"].get("lan_down_grace_seconds", 120))
        )
        self.cancel_snooze = max(
            0.0, float(config["detection"].get("cancel_snooze_seconds", 300))
        )
        self.partial_alert = max(
            0.0, float(config["detection"].get("partial_alert_seconds", 600))
        )
        self.rdp_alerts = bool(config["detection"].get("rdp_session_alerts", True))
        self._rdp_watch: set[int] = set()
        self._next_session_check = 0.0
        self._next_marker = 0.0
        self._farewell_sent = False
        self.previous_exit: dict | None = None
        self.delay = max(0, int(config["shutdown"]["delay_seconds"]))
        self.restore_cancels = bool(config["shutdown"]["cancel_on_restore"])

        # Set while the plugs, gateway and internet are all unreachable and the
        # whole-LAN grace period is running. Cleared as soon as anything is back.
        self.lan_down_since: float | None = None
        # Suppress new outage alarms until this timestamp (set by a manual cancel).
        self.snooze_until = 0.0
        self._last_snooze_log = 0.0
        # Per-plug "unreachable since" while the other plug still answers, used
        # for the reduced-coverage warning. Keyed by MAC when known.
        self._partial_since: dict[str, float] = {}
        self._partial_alerted: set[str] = set()

        if simulate:
            # Keep the demo short so the whole flow can be watched end to end.
            self.interval = min(self.interval, 4.0)
            self.delay = min(self.delay, 20)
            self.confirm_wait = min(self.confirm_wait, 2.0)
            self.lan_grace = min(self.lan_grace, 6.0)
            self.cancel_snooze = min(self.cancel_snooze, 20.0)
            self.partial_alert = min(self.partial_alert, 12.0)
            self.dry_run = True

        self.plug = config["plug"]
        self.notify_cfg = config["notify"]

        # Remote delivery (phone) is independent of the local tray/toast path.
        self.dispatcher = notify_channels.Dispatcher(config)
        self.remote: remote_commands.RemoteCommands | None = None
        self.config_path = paths.CONFIG_FILE
        # Set by the boot-time monitor: session 0 has no desktop, so the
        # session-end listener (a real window) is pointless there.
        self.headless = False
        # Set by the tray when it takes over from the boot monitor, so the
        # owner does not get two "monitoring started" messages in a minute.
        self.suppress_startup = False
        self._config_lock = threading.Lock()
        self._farewell: threading.Timer | None = None
        self._cancel_lock = threading.Lock()

        # Runtime control, used by the tray front-end (and by --enable/--disable).
        self._stop = threading.Event()
        self._paused = threading.Event()
        self.last_probe: probe.GroupResult | None = None
        if PAUSED_FILE.exists():
            self._paused.set()

    # -- runtime control ---------------------------------------------------- #

    @property
    def paused(self) -> bool:
        return self._paused.is_set()

    def pause(self) -> None:
        """Stop watching (and never shut down while paused)."""
        try:
            RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
            PAUSED_FILE.write_text(datetime.now().isoformat(timespec="seconds"), encoding="utf-8")
        except OSError as exc:
            log.warning("Could not persist paused state: %s", exc)
        if self.state == STATE_COUNTDOWN:
            self.cancel("monitoring disabled")
        desktop_alert.hide()
        self._paused.set()
        self._clear_partial()
        log.warning("Monitoring paused by user")

    def resume(self) -> None:
        self._paused.clear()
        self.failures = 0
        self.last_probe = None
        self.lan_down_since = None
        self.snooze_until = 0.0
        self._clear_partial()
        try:
            PAUSED_FILE.unlink()
        except OSError:
            pass
        log.info("Monitoring resumed")

    def stop(self) -> None:
        self._stop.set()
        session_end.stop()
        session_end.write_exit_marker(True, "exit")

    def status_text(self) -> str:
        primary = self.plug.get("host") or ""
        labels = self.plug.get("labels") or {}
        mac = probe.normalise_mac((self.plug.get("macs") or {}).get(primary))
        host = (labels.get(mac) if mac else "") or labels.get(primary) or primary or "not configured"
        if self.paused:
            return f"{host} - monitoring paused"
        if self.state == STATE_COUNTDOWN and self.deadline:
            left = max(0, int(self.deadline - time.time()))
            return f"{host} - POWER LOST, shutdown in {shutdown_delay_text(left)}"
        if self.state == STATE_ALERT:
            return f"{host} - POWER LOST, timer off (staying on)"
        if self.state == STATE_SHUTTING_DOWN:
            return f"{host} - shutting down"
        if self.last_probe is None:
            return f"{host} - starting"
        suffix = "" if self.timer_enabled else " (timer off)"
        if quiet.active_mode(self.dnd):
            suffix += " (alarm muted)"
        if self.last_probe.reachable:
            missing = [item for item in self.last_probe.results if not item.reachable]
            if missing:
                suffix += (
                    f" ({len(missing)} of {len(self.last_probe.results)} plugs missing)"
                )
        else:
            if self.snooze_until > time.time():
                suffix += (
                    " (alarm snoozed "
                    + shutdown_delay_text(int(self.snooze_until - time.time()))
                    + ")"
                )
            elif self.lan_down_since is not None:
                suffix += " (whole LAN down - confirming)"
        return f"{host} - {'online' if self.last_probe.reachable else 'unreachable'}{suffix}"

    def severity(self) -> str:
        """Coarse state used to colour the tray icon."""
        if self.paused:
            return "paused"
        if self.state == STATE_SHUTTING_DOWN:
            return "shutdown"
        if self.state in {STATE_COUNTDOWN, STATE_ALERT}:
            return "warning"
        if self.last_probe is None:
            return "starting"
        return "online" if self.last_probe.reachable else "warning"

    # -- persistence -------------------------------------------------------- #

    def save_state(self) -> None:
        RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
        payload = {
            "state": self.state,
            "failures": self.failures,
            "deadline": self.deadline,
            "started_at": self.started_at,
            "host": self.plug.get("host"),
            "updated_at": datetime.now().isoformat(timespec="seconds"),
        }
        try:
            STATE_FILE.write_text(json.dumps(payload, indent=2), encoding="utf-8")
        except OSError as exc:
            log.warning("Could not persist state: %s", exc)

    def resume_state(self) -> None:
        if not STATE_FILE.exists():
            return
        try:
            payload = json.loads(STATE_FILE.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return
        if payload.get("state") != STATE_COUNTDOWN:
            return
        deadline = payload.get("deadline")
        if not isinstance(deadline, (int, float)):
            return

        stamp = payload.get("updated_at")
        if isinstance(stamp, str):
            try:
                age = (datetime.now() - datetime.fromisoformat(stamp)).total_seconds()
            except ValueError:
                age = None
            if age is not None and age > max(3600.0, self.delay + 900.0):
                log.info("Ignoring stale outage state from %s (power is certainly back)", stamp)
                try:
                    STATE_FILE.unlink()
                except OSError:
                    pass
                return

        remaining = deadline - time.time()
        if remaining <= 0:
            if -remaining > 120:
                log.warning(
                    "Discarding an expired countdown (%.0f min past its deadline) - "
                    "a powered-off PC must not shut down on reboot",
                    -remaining / 60,
                )
                try:
                    STATE_FILE.unlink()
                except OSError:
                    pass
                return
            log.warning("A previous countdown had already expired - shutting down now")
            self.state = STATE_COUNTDOWN
            self.deadline = time.time()
            return
        self.state = STATE_COUNTDOWN
        self.deadline = float(deadline)
        self.started_at = payload.get("started_at") or time.time()
        log.warning(
            "Resuming an outage countdown started earlier (%s left)",
            shutdown_delay_text(int(remaining)),
        )
        self.announce(
            f"Still running on UPS - shutdown in {shutdown_delay_text(int(remaining))}",
            beep=self.notify_cfg["beep_seconds"],
            level="Warning",
        )
        if self.notify_cfg.get("desktop_overlay", True):
            desktop_alert.show(
                self.deadline,
                title="Still on UPS battery",
                message=(
                    f"Shutdown in {shutdown_delay_text(int(remaining))}.\n"
                    "Save your work now. Press Cancel to abort."
                ),
                on_cancel=lambda: self.cancel("cancelled on screen"),
            )

    # -- helpers ------------------------------------------------------------ #

    def announce(self, message: str, beep: int = 0, level: str = "Warning") -> None:
        if not self.notify_cfg.get("enabled", True):
            return
        # Do-not-disturb only silences this PC. The phone still gets its alert.
        action = quiet.action_for(
            self.dnd, critical=level.strip().lower() in {"error", "critical"}
        )
        if action == quiet.DROP:
            log.info("DND: local %s alert suppressed: %s", level, message)
            return
        if action == quiet.MUTE:
            beep = 0
        actions.notify(APP_NAME, message, beep_seconds=beep, level=level)

    # -- alarm do-not-disturb ---------------------------------------------- #

    @property
    def dnd(self) -> dict:
        return self.notify_cfg.get("dnd") or {}

    def dnd_text(self) -> str:
        return quiet.status_text(self.dnd)

    def mute_alarm(self, minutes: float | None = None, mode: str = quiet.MODE_SILENT) -> str:
        """Silence the local alarm for a while (0/None = until cleared)."""
        until = quiet.mute(minutes, mode)
        log.warning("Local alarm muted: %s", quiet.mute_text())
        what = "the PC alarm" if mode == quiet.MODE_SILENT else "the PC alarm and toast"
        verb = "is" if mode == quiet.MODE_SILENT else "are"
        if until:
            return f"Done - {what} {verb} muted until {datetime.fromtimestamp(until):%H:%M}."
        return f"Done - {what} {verb} muted until you turn it back on."

    def unmute_alarm(self) -> str:
        quiet.clear()
        log.warning("Local alarm unmuted")
        return "Done - the PC alarm is back on."

    def set_dnd_schedule(self, enabled: bool) -> str:
        dnd = self._dnd_config()
        dnd["enabled"] = bool(enabled)
        self._save_dnd()
        return f"Done - {quiet.schedule_text(dnd).lower()}."

    def set_dnd_window(self, start: str, end: str) -> str:
        dnd = self._dnd_config()
        dnd["start"] = start
        dnd["end"] = end
        dnd["enabled"] = True
        self._save_dnd()
        return f"Done - {quiet.schedule_text(dnd)}."

    def set_dnd_mode(self, mode: str) -> str:
        mode = str(mode or "").strip().lower()
        if mode not in quiet.MODES:
            return "That is not a quiet mode - use 'silent' or 'all'."
        dnd = self._dnd_config()
        dnd["mode"] = mode
        self._save_dnd()
        if mode == quiet.MODE_SILENT:
            return "Done - during DND there is no beep, but the toast still appears."
        return "Done - during DND there is no beep and no toast."

    def set_dnd_keep(self, keep: bool) -> str:
        dnd = self._dnd_config()
        dnd["keep_critical"] = bool(keep)
        self._save_dnd()
        if keep:
            return "Done - a real power cut will still beep during DND."
        return "Done - DND is completely quiet, even during a power cut."

    def _dnd_config(self) -> dict:
        notify = self.config.setdefault("notify", {})
        dnd = notify.setdefault("dnd", {})
        self.notify_cfg["dnd"] = dnd
        return dnd

    def _save_dnd(self) -> None:
        self.save_config()
        log.warning("Alarm DND settings saved: %s", quiet.schedule_text(self.dnd))

    # -- plug names --------------------------------------------------------- #

    def plug_label(self, host: str, mac: str | None = None) -> str:
        """Display name for a plug: MAC key first, then legacy address key."""
        labels = self.plug.get("labels") or {}
        normal = probe.normalise_mac(mac) or probe.normalise_mac(
            (self.plug.get("macs") or {}).get(host)
        )
        if normal and labels.get(normal):
            return str(labels[normal])
        return str(labels.get(host) or "")

    def plug_entries(self) -> list[tuple[int, str, str, str]]:
        """``(number, host, label, mac)`` for every monitored plug."""
        hosts = [self.plug.get("host") or ""] + list(self.plug.get("extra_hosts") or [])
        macs = self.plug.get("macs") or {}
        rows: list[tuple[int, str, str, str]] = []
        seen: set[str] = set()
        for host in hosts:
            host = str(host or "").strip()
            if not host or host in seen:
                continue
            seen.add(host)
            mac = probe.normalise_mac(macs.get(host)) or ""
            rows.append((len(rows) + 1, host, self.plug_label(host, mac), mac))
        return rows

    def rename_plug(self, selector: str, name: str) -> tuple[bool, str]:
        """Name a plug by number, address or current label; empty clears it.

        The name is stored against the plug's MAC when one is known, so it
        follows the hardware if the router hands out a new address.
        """
        selector = (selector or "").strip()
        name = (name or "").strip()
        rows = self.plug_entries()
        if not rows:
            return False, "No plugs are configured yet."
        if not selector:
            return False, "Which plug? Use the number from /plugs."

        chosen: tuple[int, str, str, str] | None = None
        if selector.isdigit():
            wanted = int(selector)
            chosen = next((row for row in rows if row[0] == wanted), None)
        if chosen is None:
            lowered = selector.lower()
            chosen = next((row for row in rows if row[1].lower() == lowered), None)
        if chosen is None:
            chosen = next(
                (row for row in rows if row[2] and row[2].lower() == lowered), None
            )
        if chosen is None:
            chosen = next(
                (row for row in rows if row[3] and row[3].lower() == lowered), None
            )
        if chosen is None:
            return False, (
                f"No plug matches <code>{notify_channels.escape_html(selector[:32])}</code>. "
                "Send /plugs to see the numbers."
            )

        _number, host, old, mac = chosen
        labels = self.plug.setdefault("labels", {})
        # Remove the old name wherever it was stored (address or MAC key).
        labels.pop(host, None)
        if mac:
            labels.pop(mac, None)
        if name in {"-", "none", "clear"}:
            self.save_config()
            self.last_probe = None  # force the next status to show the address
            return True, f"Done - the name for {host} was cleared."

        name = name[:32]
        labels[mac or host] = name
        self.save_config()
        # Keep the current probe result in step with the new label.
        if self.last_probe is not None:
            self.last_probe.labels[mac or host] = name
        log.warning(
            "Plug %s%s renamed from %r to %r",
            host,
            f" ({mac})" if mac else "",
            old or host,
            name,
        )
        return True, f"Done - {host} is now called <b>{notify_channels.escape_html(name)}</b>."

    def _learn_plug_identity(self, group: "probe.GroupResult") -> None:
        """Remember each plug's MAC and move legacy address-keyed names to it."""
        macs = self.plug.setdefault("macs", {})
        labels = self.plug.setdefault("labels", {})
        changed = False
        for result in group.results:
            mac = probe.normalise_mac(result.mac)
            if not result.host or not mac:
                continue
            if macs.get(result.host) != mac:
                macs[result.host] = mac
                changed = True
            # Old configs keyed names by IP. Re-key on first sight so a later
            # DHCP change cannot leave the name on the wrong device.
            if result.host in labels:
                name = labels.pop(result.host)
                if name and mac not in labels:
                    labels[mac] = name
                changed = True
                log.info("Linked plug name %r to MAC %s", name, mac)
        if changed:
            self.save_config()

    # -- telegram users ----------------------------------------------------- #

    def remember_user_name(self, user_id, name: str) -> None:
        """Cache the display name that came with a Telegram message."""
        try:
            key = str(int(user_id))
        except (TypeError, ValueError):
            return
        name = (name or "").strip()
        if not name:
            return
        telegram = (
            self.config.setdefault("notify", {})
            .setdefault("channels", {})
            .setdefault("telegram", {})
        )
        names = telegram.setdefault("names", {})
        if names.get(key) == name:
            return
        names[key] = name
        self.save_config()
        log.info("Learned Telegram name for %s: %s", key, name)

    def telegram_users(self) -> list[tuple[int, str, tuple[str, ...], bool]]:
        """``(id, name, rights, is_owner)`` for everyone who may use the bot.

        ``telegram.users`` is the source of truth. Older configs stored rights
        in ``allowed_users`` (view-only) and ``admins`` (everything); those are
        merged in so an upgrade changes nothing until the owner edits people.
        """
        telegram = self._telegram_section()
        names = {
            str(key): str(value)
            for key, value in (telegram.get("names") or {}).items()
        }
        owners = self.telegram_owner_ids()
        allowed = notify_channels._parse_ids(telegram.get("allowed_users"))
        admins = notify_channels._parse_ids(telegram.get("admins"))
        stored: dict[int, frozenset[str]] = {}
        raw_users = telegram.get("users") or {}
        if isinstance(raw_users, dict):
            for key, value in raw_users.items():
                try:
                    user_id = int(key)
                except (TypeError, ValueError):
                    continue
                stored[user_id] = permissions.normalize(value)
        rows: list[tuple[int, str, tuple[str, ...], bool]] = []
        for user_id in sorted(owners | allowed | admins | set(stored)):
            is_owner = user_id in owners
            rights: set[str] = set(permissions.ALL) if is_owner else set(stored.get(user_id, ()))
            if user_id in allowed:
                rights |= permissions.DEFAULT
            if user_id in admins:
                rights |= permissions.ALL
            ordered = tuple(
                name for name in permissions.ORDER if name in rights
            )
            rows.append((user_id, names.get(str(user_id), ""), ordered, is_owner))
        return rows

    def _telegram_section(self) -> dict:
        return (
            self.config.setdefault("notify", {})
            .setdefault("channels", {})
            .setdefault("telegram", {})
        )

    def telegram_owner_ids(self) -> set[int]:
        telegram = self._telegram_section()
        return notify_channels._parse_ids(
            telegram.get("chat_id"), telegram.get("owner_id")
        )

    def set_telegram_user(self, user_id: int, perms: frozenset[str] | set[str]) -> None:
        """Store one person's rights and drop any legacy grant for them.

        The live Telegram channel reads ``telegram.users`` on every message, so
        a change applies immediately without a restart.
        """
        telegram = self._telegram_section()
        users = telegram.setdefault("users", {})
        if not isinstance(users, dict):
            users = {}
            telegram["users"] = users
        users[str(int(user_id))] = [
            name for name in permissions.ORDER if name in perms
        ]
        for key in ("allowed_users", "admins"):
            current = telegram.get(key) or []
            telegram[key] = [
                value
                for value in current
                if not _same_telegram_id(value, user_id)
            ]
        self.save_config()
        log.warning(
            "Telegram rights for %s set to: %s",
            user_id,
            ", ".join(users[str(int(user_id))]) or "none",
        )

    def remove_telegram_user(self, user_id: int) -> bool:
        telegram = self._telegram_section()
        existed = False
        users = telegram.get("users") or {}
        if isinstance(users, dict):
            for key in list(users):
                if _same_telegram_id(key, user_id):
                    users.pop(key, None)
                    existed = True
        for key in ("allowed_users", "admins"):
            current = telegram.get(key) or []
            kept = [value for value in current if not _same_telegram_id(value, user_id)]
            if len(kept) != len(current):
                existed = True
            telegram[key] = kept
        if existed:
            self.save_config()
            log.warning("Telegram rights removed for %s", user_id)
        return existed

    def probe_once(self) -> probe.GroupResult:
        if self.simulate:
            return probe.GroupResult(
                [
                    probe.ProbeResult(
                        host=self.plug.get("host") or "simulated",
                        reachable=False,
                        note="simulated outage",
                    )
                ]
            )
        hosts = [self.plug.get("host") or ""] + list(self.plug.get("extra_hosts") or [])
        hosts = [host for host in hosts if host]
        group = probe.probe_group(
            hosts=hosts,
            ports=self.plug.get("ports") or [80],
            timeout=float(self.plug["timeout_seconds"]),
            ping_enabled=bool(self.plug["ping_enabled"]),
            expected_mac=self.plug.get("mac"),
            labels=self.plug.get("labels") or {},
            macs=self.plug.get("macs") or {},
        )
        if group.reachable:
            self._learn_plug_identity(group)
            return group

        # A WiFi plug can take seconds to answer after idling. Give a miss one
        # more chance with a generous timeout before it counts as a failure -
        # a false "outage" costs a remote session.
        time.sleep(1.0)
        retry = probe.probe_group(
            hosts=hosts,
            ports=self.plug.get("ports") or [80],
            timeout=float(self.plug["timeout_seconds"]) * 2.5,
            ping_enabled=bool(self.plug["ping_enabled"]),
            expected_mac=self.plug.get("mac"),
            labels=self.plug.get("labels") or {},
            macs=self.plug.get("macs") or {},
        )
        if retry.reachable:
            log.info("Plug answered on the slow retry - treating as online")
            self._learn_plug_identity(retry)
        return retry

    def network_context(self) -> dict:
        gateway = probe.default_gateway()
        gateway_ok = probe.ping(gateway) if gateway else False
        internet_ok = probe.internet_reachable()
        return {"gateway": gateway, "gateway_ok": gateway_ok, "internet_ok": internet_ok}

    def cancel_file_present(self) -> bool:
        if CANCEL_FILE.exists():
            try:
                CANCEL_FILE.unlink()
            except OSError:
                pass
            return True
        return False

    # -- state machine ------------------------------------------------------ #

    def run(self) -> int:
        if not self.plug.get("host") and not self.simulate:
            log.error("plug.host is empty - run 'upsguard.py --discover' to find the plug")
            return 2

        log.info(
            "%s starting | plug %s | poll %ss | trigger after %s miss(es) | "
            "grace %s | mode %s%s",
            APP_NAME,
            self.plug.get("host") or "SIMULATED",
            self.interval,
            self.threshold,
            shutdown_delay_text(self.delay),
            self.config["shutdown"]["mode"],
            " | DRY RUN" if self.dry_run else "",
        )
        self.resume_state()

        # Remote cancel buttons (Telegram) and any alerts spooled by a previous run.
        self.remote = remote_commands.RemoteCommands(self)
        self.dispatcher.start(
            on_cancel=lambda: self.cancel("cancelled remotely"),
            on_command=self.remote.handle,
            on_exec=self.remote.exec_shell,
        )
        self._link_exec_status()
        self.dispatcher.flush_spool()
        previous_exit = session_end.read_exit_marker()
        # Keep it: the marker is overwritten with "running" right away, and
        # /last answers "how did the previous run end?".
        self.previous_exit = previous_exit
        self.announce_startup(previous_exit)
        session_end.write_exit_marker(False, "running", new_run=True)
        if (
            self.notify_cfg.get("announce_session_end", True)
            and not self.simulate
            and not self.headless
        ):
            session_end.start(self._on_session_end, self._on_session_end_cancelled)

        try:
            while not self._stop.is_set():
                tick_started = time.time()

                # Honour --disable / --enable from another process, and let the
                # tray toggle be the single source of truth.
                external_paused = PAUSED_FILE.exists()
                if external_paused and not self._paused.is_set():
                    self.pause()
                elif not external_paused and self._paused.is_set():
                    self.resume()

                # A settings window saved config.json from another process (the
                # tray opens it in-process, `--settings` does not). Checked even
                # while paused, so new plugs apply the moment watching resumes.
                if paths.RELOAD_FILE.exists():
                    try:
                        paths.RELOAD_FILE.unlink()
                    except FileNotFoundError:
                        pass
                    try:
                        self.reload_config(load_config(self.config_path))
                    except Exception:  # noqa: BLE001 - keep watching no matter what
                        log.exception("Could not reload the saved settings")

                if self._paused.is_set():
                    self._stop.wait(min(self.interval, 2.0))
                    continue

                if self.cancel_file_present():
                    self.cancel("cancelled on request")

                result = self.probe_once()
                self.last_probe = result
                self.evaluate(result)
                self.maybe_watch_sessions()
                if time.time() >= self._next_marker:
                    session_end.touch_running()
                    self._next_marker = time.time() + session_end.TOUCH_INTERVAL

                if self.state == STATE_SHUTTING_DOWN:
                    if self.dry_run:
                        log.info("DRY RUN: shutdown suppressed - nothing was powered off")
                        if self.simulate:
                            self.reset_online()
                            log.info("Simulation complete. Point plug.host at the plug and install the task.")
                            return 0
                        self.reset_online()
                    else:
                        return 0

                if self.state == STATE_COUNTDOWN and self.deadline is not None:
                    if time.time() >= self.deadline:
                        self.begin_shutdown()

                elapsed = time.time() - tick_started
                self._stop.wait(max(0.5, self.interval - elapsed))
        except KeyboardInterrupt:
            log.info("Stopped by user")
            return 0
        finally:
            self.dispatcher.stop()
        return 0

    def evaluate(self, result: "probe.GroupResult") -> None:
        now = time.time()

        if result.reachable:
            if self.failures:
                log.info("Plug answered again after %s failed probe(s): %s", self.failures, result.describe())
            self.failures = 0
            self.lan_down_since = None
            self.snooze_until = 0.0
            if self.state in {STATE_COUNTDOWN, STATE_ALERT}:
                if self.restore_cancels:
                    self.cancel("mains power looks restored", snooze=False)
                else:
                    log.warning("Plug is back but cancel_on_restore is off - shutdown stands")
            elif self.state == STATE_ONLINE and now - self.last_heartbeat > 900:
                log.info("Plug online (%s) - watching", result.describe())
                self.last_heartbeat = now
            self.maybe_follow_partial(result)
            self._track_partial(result)
            return

        # All plugs are down: the outage path owns the alarms now.
        self._clear_partial()
        self.failures = min(self.failures + 1, self.threshold)

        if self.state == STATE_COUNTDOWN:
            remaining = int((self.deadline or now) - now)
            log.warning(
                "Still unreachable (%s left): %s",
                shutdown_delay_text(max(0, remaining)),
                result.describe(),
            )
            repeat = int(self.notify_cfg.get("repeat_every_seconds") or 0)
            if repeat and now - self.last_notice >= repeat:
                self.last_notice = now
                self.announce(
                    f"No mains power. Shutting down in {shutdown_delay_text(remaining)}. "
                    "Run 'cancel-shutdown.cmd' to abort.",
                    beep=self.notify_cfg["beep_seconds"],
                    level="Warning",
                )
            return

        # A manual cancel is a clear "do not alarm me again right now". Without
        # this, a still-unreachable plug re-confirms the outage ~30 s later and
        # re-arms the countdown the owner just cancelled.
        if self.state == STATE_ONLINE and self.snooze_until:
            if now < self.snooze_until:
                if now - self._last_snooze_log >= 60:
                    self._last_snooze_log = now
                    log.info(
                        "Outage alarm snoozed for %s after the cancel - still watching",
                        shutdown_delay_text(int(self.snooze_until - now)),
                    )
                return
            log.info("Cancel snooze expired - outages can alarm again")
            self.snooze_until = 0.0

        log.warning("Probe failed (%s/%s): %s", self.failures, self.threshold, result.describe())

        if self.state == STATE_ALERT:
            repeat = max(60, int(self.notify_cfg.get("repeat_every_seconds") or 0))
            if now - self.last_notice >= repeat:
                self.last_notice = now
                log.warning("Still on battery with the timer off: %s", result.describe())
                self.announce(
                    "Still on UPS battery. Auto-shutdown is OFF - nothing will power off.",
                    beep=self.notify_cfg["beep_seconds"],
                    level="Error",
                )
            return

        if self.state == STATE_ONLINE and self.failures >= self.threshold:
            if self.confirm_outage(result):
                self.start_countdown()

    def _partial_key(self, item: "probe.ProbeResult") -> str:
        """Stable identity for one plug, so a DHCP move is the same device."""
        mac = probe.normalise_mac(item.mac) or probe.normalise_mac(
            (self.plug.get("macs") or {}).get(item.host)
        )
        return mac or item.host

    def _clear_partial(self) -> None:
        self._partial_since.clear()
        self._partial_alerted.clear()

    def _track_partial(self, result: "probe.GroupResult") -> None:
        """Warn once when one plug is missing while another still answers.

        A single missing plug does not look like an outage (the group is still
        reachable), but it silently halves the coverage: a real power cut on
        the dead plug's circuit would no longer be seen. This produces one
        Telegram/tray warning per missing-plug event, not a repeating alarm.
        """
        if self.partial_alert <= 0 or len(result.results) < 2:
            return
        now = time.time()
        current = {self._partial_key(item) for item in result.results}
        for stale in set(self._partial_since) - current:
            # The plug moved (DHCP) or was removed from the config: drop its
            # timer instead of warning about an address that no longer exists.
            self._partial_since.pop(stale, None)
            self._partial_alerted.discard(stale)
        for item in result.results:
            key = self._partial_key(item)
            label = result.name_for(item.host)
            if item.reachable:
                if key in self._partial_since:
                    log.info("%s is answering again - full coverage restored", label)
                self._partial_since.pop(key, None)
                self._partial_alerted.discard(key)
                continue
            since = self._partial_since.setdefault(key, now)
            if key in self._partial_alerted:
                continue
            waited = now - since
            if waited < self.partial_alert:
                continue
            self._partial_alerted.add(key)
            waited_text = shutdown_delay_text(int(waited))
            log.warning(
                "%s has been unreachable for %s while another plug answers - "
                "monitoring continues with reduced coverage",
                label,
                waited_text,
            )
            self.announce(
                f"{label} is not answering. UPSGuard is watching the remaining plug only.",
                beep=0,
                level="Warning",
            )
            self.dispatcher.send(
                notify_channels.Alert(
                    title="Plug missing - protection reduced",
                    message=(
                        f"{socket.gethostname()}: {label} ({item.host}) has been "
                        f"unreachable for {waited_text}. Another plug still answers, "
                        "so monitoring continues - but with one sensor instead of two. "
                        "Check that plug's power and WiFi when you can."
                    ),
                    severity="warning",
                    event="warning",
                )
            )

    def maybe_follow_partial(self, result: "probe.GroupResult") -> None:
        """Follow an address change even when another plug keeps the group up.

        Without this a single plug moved by DHCP would sit at a stale address
        (and look offline) until someone noticed, because only an all-down group
        reaches ``confirm_outage``. Throttled so an intentionally unplugged
        plug does not trigger a subnet scan every poll.
        """
        if self.simulate or all(item.reachable for item in result.results):
            return
        now = time.time()
        if now - self._last_follow < 600:
            return
        self._last_follow = now
        if self.follow_moved_plugs():
            log.warning("A plug changed address after the router rebooted - updated the saved layout")

    def follow_moved_plugs(self) -> bool:
        """Adopt a new DHCP address for a plug we already know by MAC.

        Returns True when the saved layout changed. This is what stops a router
        reboot from being mistaken for a power cut (and keeps plug names right).
        """
        known: dict[str, str] = {}
        for host, mac in (self.plug.get("macs") or {}).items():
            normal = probe.normalise_mac(mac)
            if normal and host:
                known[normal] = str(host)
        primary_mac = probe.normalise_mac(self.plug.get("mac"))
        if primary_mac and self.plug.get("host"):
            known.setdefault(primary_mac, str(self.plug["host"]))
        if not known:
            return False

        try:
            found = probe.find_by_mac(
                set(known), ports=self.plug.get("ports") or (80, 443)
            )
        except Exception:  # noqa: BLE001 - a lookup failure must not block an alert
            log.exception("Could not look for the plugs at new addresses")
            return False

        changed = False
        macs = self.plug.setdefault("macs", {})
        primary = str(self.plug.get("host") or "")
        for mac, entry in found.items():
            new_host = str(entry.get("ip") or "").strip()
            old_host = known.get(mac)
            if not new_host or not old_host or new_host == old_host:
                continue
            if old_host == primary:
                self.plug["host"] = new_host
                primary = new_host
            else:
                extras = [
                    new_host if str(host) == old_host else host
                    for host in (self.plug.get("extra_hosts") or [])
                ]
                self.plug["extra_hosts"] = list(dict.fromkeys(extras))
            macs.pop(old_host, None)
            macs[new_host] = mac
            log.warning(
                "Plug moved from %s to %s (same MAC %s) - following it",
                old_host,
                new_host,
                mac,
            )
            changed = True

        if changed:
            self.save_config()
            self.last_probe = None
        return changed

    def confirm_outage(self, first: "probe.GroupResult") -> bool:
        """Second look, so a momentary WiFi hiccup cannot trigger a shutdown.

        When the plugs, the gateway *and* the internet are all unreachable, a
        router reboot looks exactly like a power cut. ``lan_down_grace_seconds``
        makes that state persist before the countdown starts, so a reboot can
        finish first. A real outage still proceeds once the wait is over.
        """
        waiting_lan = self.lan_down_since is not None
        if self.confirm_wait and not waiting_lan:
            # Only the first confirmation sleeps/probes; while the whole-LAN
            # grace is running the normal poll is already the re-check.
            log.info("Confirming outage in %ss", self.confirm_wait)
            time.sleep(self.confirm_wait)
            second = self.probe_once()
            if second.reachable:
                log.info("False alarm - plug answered on the confirmation probe")
                self.failures = 0
                self.lan_down_since = None
                return False
        else:
            second = self.last_probe or first

        context = self.network_context()
        self.failures = self.threshold

        # A router reboot can hand the plugs new DHCP addresses. That looks
        # exactly like a power cut at the old address, so before declaring an
        # outage look for the same hardware elsewhere on the LAN.
        if context["gateway_ok"] and self.follow_moved_plugs():
            retry = self.probe_once()
            if retry.reachable:
                log.warning("Plugs answered at their new addresses - this was not an outage")
                self.failures = 0
                self.lan_down_since = None
                self.last_probe = retry
                return False
            second = retry

        whole_lan_down = not context["internet_ok"] and not context["gateway_ok"]
        if whole_lan_down:
            policy = str(self.config["detection"].get("network_down_policy", "shutdown")).lower()
            log.warning("The whole LAN looks down as well (router may share the dead circuit)")
            if policy == "ignore":
                self.lan_down_since = None
                log.error(
                    "network_down_policy=ignore - not treating this as a power outage. "
                    "The PC is still on UPS; check the plug and network."
                )
                return False
            if self.lan_grace > 0:
                now = time.time()
                if self.lan_down_since is None:
                    self.lan_down_since = now
                    log.warning(
                        "The whole LAN is down too - waiting %s before counting down, "
                        "so a router reboot is not mistaken for a power cut",
                        shutdown_delay_text(int(self.lan_grace)),
                    )
                    return False
                waited = now - self.lan_down_since
                if waited < self.lan_grace:
                    log.info(
                        "Whole LAN still down (%.0fs of %.0fs) - still waiting",
                        waited,
                        self.lan_grace,
                    )
                    return False
                log.warning(
                    "Whole LAN has been down for %.0fs - treating it as a real outage",
                    waited,
                )
        elif self.lan_down_since is not None:
            log.warning("Gateway is back - the whole-LAN doubt no longer applies")

        self.lan_down_since = None
        log.warning(
            "OUTAGE CONFIRMED: %s | gateway %s (%s) | internet %s",
            second.describe(),
            context["gateway"] or "n/a",
            "up" if context["gateway_ok"] else "down",
            "up" if context["internet_ok"] else "down",
        )
        return True

    def start_countdown(self) -> None:
        if not self.timer_enabled:
            self.start_alert_only()
            return

        self.state = STATE_COUNTDOWN
        self.started_at = time.time()
        self.deadline = self.started_at + self.delay
        self.last_notice = time.time()
        self.save_state()

        message = (
            f"Mains power lost (plug offline). Shutting down in {shutdown_delay_text(self.delay)}. "
            "Run 'cancel-shutdown.cmd' to abort."
        )
        log.warning("Countdown started: %s", message)
        self.announce(message, beep=self.notify_cfg["beep_seconds"], level="Error")

        if self.notify_cfg.get("desktop_overlay", True):
            desktop_alert.show(
                self.deadline,
                title="Mains power lost - running on UPS",
                message=(
                    f"{socket.gethostname()} will shut down in "
                    f"{shutdown_delay_text(self.delay)}.\n"
                    "Save your work now. Press Cancel to abort."
                ),
                on_cancel=lambda: self.cancel("cancelled on screen"),
            )

        self.dispatcher.send(
            notify_channels.Alert(
                title="Power lost - PC is on UPS battery",
                message=(
                    f"{socket.gethostname()}: mains power is gone. "
                    f"Shutting down in {shutdown_delay_text(self.delay)}. "
                    "Reply 'cancel' if this is a false alarm."
                ),
                severity="critical",
                event="outage",
                allow_cancel=True,
            )
        )

    def start_alert_only(self) -> None:
        """Timer is off: warn loudly, but never power the PC off."""
        self.state = STATE_ALERT
        self.started_at = time.time()
        self.deadline = None
        self.last_notice = time.time()
        self.save_state()

        message = (
            "Mains power lost (plug offline). The auto-shutdown timer is OFF, "
            "so this PC keeps running until the UPS battery runs out."
        )
        log.warning("ALERT ONLY: %s", message)
        self.announce(message, beep=self.notify_cfg["beep_seconds"], level="Error")

        if self.notify_cfg.get("desktop_overlay", True):
            desktop_alert.show(
                time.time(),
                countdown=False,
                title="Mains power lost - timer OFF",
                message=(
                    f"{socket.gethostname()} is on UPS battery.\n"
                    "Auto-shutdown is disabled, so nothing will power off. Save your work."
                ),
                on_cancel=lambda: self.cancel("dismissed on screen"),
            )

        self.dispatcher.send(
            notify_channels.Alert(
                title="Power lost - auto-shutdown is OFF",
                message=(
                    f"{socket.gethostname()}: mains power is gone, but the timer is "
                    "disabled, so the PC will NOT shut itself down. "
                    "Send /timer on to re-arm it."
                ),
                severity="critical",
                event="outage",
                allow_cancel=True,
            )
        )

    # -- the timer switch, shared by the tray, the CLI and Telegram ---------- #

    @property
    def timer_enabled(self) -> bool:
        return not paths.TIMER_OFF_FILE.exists()

    def set_timer(self, enabled: bool) -> None:
        paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
        if enabled:
            try:
                paths.TIMER_OFF_FILE.unlink()
            except FileNotFoundError:
                pass
            log.warning("Auto-shutdown timer ENABLED")
        else:
            paths.TIMER_OFF_FILE.write_text(
                datetime.now().isoformat(timespec="seconds"), encoding="utf-8"
            )
            log.warning("Auto-shutdown timer DISABLED - outages alert but never power off")
            self.disarm_farewell()
            actions.cancel_pending_shutdown()
            if self.state == STATE_COUNTDOWN:
                self.cancel("auto-shutdown timer disabled")
            elif self.state == STATE_ALERT:
                desktop_alert.hide()
        self.save_state()

    def set_delay(self, seconds: int) -> None:
        """Change the grace period and persist it for the next run."""
        seconds = max(30, int(seconds))
        self.delay = seconds
        self.config.setdefault("shutdown", {})["delay_seconds"] = seconds
        self.save_config()
        log.warning("Shutdown grace period set to %s", shutdown_delay_text(seconds))

    @property
    def overlay_enabled(self) -> bool:
        return bool(self.notify_cfg.get("desktop_overlay", True))

    def set_overlay(self, enabled: bool) -> None:
        """Turn the full-screen warning on/off without touching Telegram.

        Remote alerts are a separate channel: silencing the screen during a
        Moonlight session must never silence the phone as well.
        """
        self.notify_cfg["desktop_overlay"] = bool(enabled)
        self.config.setdefault("notify", {})["desktop_overlay"] = bool(enabled)
        self.save_config()
        if not enabled:
            desktop_alert.hide()
        log.warning(
            "Full-screen alerts %s (remote alerts are unaffected)",
            "enabled" if enabled else "disabled",
        )

    def send_test_notification(self) -> str:
        """Send a test alert through the configured phone channels."""
        if not self.dispatcher.active:
            return "No remote channels are enabled - open Settings > Alerts."
        self.dispatcher.send(
            notify_channels.Alert(
                title="UPSGuard test message",
                message=(
                    f"{socket.gethostname()}: if you can read this, remote alerts work. "
                    "Send /menu for the control buttons."
                ),
                severity="warning",
                event="test",
            ),
            wait=True,
        )
        return "Test message sent."

    def save_config(self) -> None:
        try:
            with self._config_lock:
                self.config_path.parent.mkdir(parents=True, exist_ok=True)
                self.config_path.write_text(
                    json.dumps(self.config, indent=2) + "\n", encoding="utf-8"
                )
        except OSError as exc:
            log.warning("Could not save config: %s", exc)

    def reload_config(self, config: dict) -> None:
        """Apply settings from the settings window without a restart.

        Plug, detection and shutdown changes are just attributes. The delivery
        layer is only rebuilt when the channels themselves changed, so saving
        an unrelated tab does not interrupt the Telegram listener (which would
        drop one poll of commands).
        """
        old_delivery = self._delivery_signature(self.config)
        self.config = config
        detection = config.get("detection") or {}
        shutdown = config.get("shutdown") or {}

        self.interval = max(2.0, float(detection.get("poll_interval_seconds", self.interval)))
        self.threshold = max(1, int(detection.get("failure_threshold", self.threshold)))
        self.confirm_wait = max(0.0, float(detection.get("confirm_recheck_seconds", self.confirm_wait)))
        self.lan_grace = max(
            0.0, float(detection.get("lan_down_grace_seconds", self.lan_grace))
        )
        self.cancel_snooze = max(
            0.0, float(detection.get("cancel_snooze_seconds", self.cancel_snooze))
        )
        self.partial_alert = max(
            0.0, float(detection.get("partial_alert_seconds", self.partial_alert))
        )
        self.delay = max(0, int(shutdown.get("delay_seconds", self.delay)))
        self.restore_cancels = bool(shutdown.get("cancel_on_restore", self.restore_cancels))

        self.plug = config["plug"]
        self.notify_cfg = config["notify"]
        if not self.simulate:
            self.dry_run = bool(config.get("dry_run", self.dry_run))

        if self._delivery_signature(config) != old_delivery:
            was_running = self.remote is not None
            try:
                self.dispatcher.stop()
            except Exception:  # noqa: BLE001 - a stuck poll must not block the save
                log.exception("Could not stop the old notification dispatcher")

            self.dispatcher = notify_channels.Dispatcher(config)

            if was_running:
                self.remote = remote_commands.RemoteCommands(self)
                self.dispatcher.start(
                    on_cancel=lambda: self.cancel("cancelled remotely"),
                    on_command=self.remote.handle,
                    on_exec=self.remote.exec_shell,
                )
                self._link_exec_status()
                self.dispatcher.flush_spool()

        log.warning(
            "Settings reloaded | plug %s | poll %ss | trigger after %s miss(es) | grace %s | mode %s",
            self.plug.get("host") or "SIMULATED",
            self.interval,
            self.threshold,
            shutdown_delay_text(self.delay),
            shutdown.get("mode", "shutdown"),
        )

    @staticmethod
    def _delivery_signature(config: dict) -> dict:
        notify = (config or {}).get("notify") or {}
        return {
            "channels": notify.get("channels") or {},
            "timeout_seconds": notify.get("timeout_seconds", 8),
            "retries": notify.get("retries", 3),
        }

    def cancel(self, reason: str, snooze: bool | None = None) -> None:
        # A human cancel silences the next alarm for a while; a restore or a
        # pause must not, otherwise a real outage right after would be missed.
        if snooze is None:
            snooze = reason.startswith("cancelled") or reason == "remote power action"
        with self._cancel_lock:
            was_counting = self.state == STATE_COUNTDOWN
            was_alerting = was_counting or self.state == STATE_ALERT
            log.warning("Cancelling countdown: %s", reason)
            self.disarm_farewell()
            self.reset_online()
            if snooze and self.cancel_snooze > 0:
                self.snooze_until = time.time() + self.cancel_snooze
                log.warning(
                    "New outage alarms suppressed for %s after this cancel",
                    shutdown_delay_text(int(self.cancel_snooze)),
                )
            actions.cancel_pending_shutdown()
        desktop_alert.hide()
        self.announce(
            "Outage alert cleared - shutdown cancelled." if was_counting
            else "Outage alert cleared.", beep=0, level="Info"
        )
        if was_alerting:
            self.dispatcher.send(
                notify_channels.Alert(
                    title="Shutdown cancelled",
                    message=f"{socket.gethostname()}: {reason}. The PC keeps running.",
                    severity="info",
                    event="restored",
                ),
                wait=True,
            )

    # -- remote control ----------------------------------------------------- #

    def remote_cancel(self) -> str:
        """Abort whatever the owner asked to undo: countdown or scheduled power."""
        if self.state == STATE_COUNTDOWN:
            self.cancel("cancelled remotely")
            return "Outage countdown cancelled - the PC stays on."
        if (
            self.cancel_snooze > 0
            and self.last_probe is not None
            and not self.last_probe.reachable
        ):
            # The owner asked to stop the alarms before the countdown even
            # started (e.g. during a router reboot). Silence the next one too.
            self.snooze_until = time.time() + self.cancel_snooze
            log.warning(
                "Remote cancel: outage alarms suppressed for %s",
                shutdown_delay_text(int(self.cancel_snooze)),
            )
            return (
                "No countdown is running. New outage alarms are snoozed for "
                f"{shutdown_delay_text(int(self.cancel_snooze))} - the PC stays on."
            )
        self.disarm_farewell()
        actions.cancel_pending_shutdown()
        desktop_alert.hide()
        log.warning("Remote cancel: aborted any scheduled power action")
        return "Cancelled. Nothing is scheduled to happen."

    def remote_power(self, action: str, seconds: int) -> str:
        """Run a power action requested from the owner's phone."""
        if action in {"sleep", "hibernate"}:
            if self.state == STATE_COUNTDOWN:
                self.cancel("remote power action")
            if self.dry_run:
                return f"DRY RUN: would {action} now."
            # Deliver the confirmation first: once the machine suspends, the
            # network is gone and nothing else can be sent.
            self.send_farewell(action)
            code = actions.system_shutdown(action)
            if code != 0:
                return f"Windows refused the {action} request (exit {code})."
            return f"{action.capitalize()} requested - this session is about to drop."

        if self.state == STATE_COUNTDOWN:
            self.cancel("remote power action")

        if self.dry_run:
            return f"DRY RUN: would {action} in {shutdown_delay_text(seconds)}."

        code = actions.schedule_power(action, seconds, comment="Requested from Telegram")
        if code != 0:
            return f"Windows refused the {action} request (exit {code})."

        self.arm_farewell(action, seconds)
        self.show_countdown_overlay(action, seconds)
        return (
            f"{action.capitalize()} in {shutdown_delay_text(seconds)}. "
            "You will get a final message just before it happens. "
            "Send /cancel or press Cancel on screen to abort."
        )

    # -- the other side of a shutdown: say goodbye, then say hello ---------- #

    def arm_farewell(self, action: str, seconds: int) -> None:
        """Send the 'going down now' message shortly before Windows acts.

        The PC cannot report anything once it is powered off, so the last
        message has to leave while the network is still up. This is the only
        reliable proof you get that the shutdown really happened.
        """
        self.disarm_farewell()
        lead = float(seconds) - 20.0 if seconds > 30 else 0.0
        timer = threading.Timer(max(0.0, lead), self.send_farewell, args=(action,))
        timer.daemon = True
        self._farewell = timer
        timer.start()

    def disarm_farewell(self) -> None:
        timer, self._farewell = self._farewell, None
        if timer is not None:
            timer.cancel()
        # Every caller of this is aborting the shutdown, so nothing has been
        # announced for a *future* one: let the next real shutdown speak.
        self._farewell_sent = False

    def send_farewell(self, action: str, urgent: bool = False) -> None:
        # Record how this run ended even if the message cannot be delivered.
        session_end.mark_exit(action)
        # Whatever happens next, the user has now been told how this ends.
        # Windows will also broadcast its own shutdown a moment later, and that
        # must not produce a second, contradictory message.
        self._farewell_sent = True
        if not self.notify_cfg.get("announce_shutdown", True):
            log.info("Farewell message disabled by settings")
            return
        host = socket.gethostname()
        if action == "restart":
            title = "Restarting now"
            message = f"{host}: rebooting now. You can reconnect in a minute or two."
        elif action == "sleep":
            title = "Sleeping now"
            message = f"{host}: suspending now. The PC is unreachable until it wakes."
        elif action == "hibernate":
            title = "Hibernating now"
            message = f"{host}: hibernating now. The PC stays off until it is woken."
        elif action == "logoff":
            title = "Session ending"
            message = (
                f"{host}: the Windows session is signing out. The PC stays on, "
                "but UPSGuard stops until you sign back in."
            )
        elif action == "windows":
            title = "PC is shutting down"
            message = (
                f"{host}: Windows is shutting down or restarting now (it was not "
                "UPSGuard). This PC will be unreachable until it boots again."
            )
        else:
            title = "Shutting down now"
            message = (
                f"{host}: powering off now. This PC will be unreachable until it "
                "boots again - UPSGuard will message you when it is back."
            )
        log.warning("Farewell: %s", title)
        alert = notify_channels.Alert(
            title=title, message=message, severity="warning", event="shutdown"
        )
        if urgent:
            # Windows terminates this process the moment the session-end window
            # procedure returns, so the message has to leave inside that call.
            # send_now bounds the attempt and queues anything it cannot deliver.
            self.dispatcher.send_now(alert, budget=FAREWELL_BUDGET)
        else:
            self.dispatcher.send(alert, wait=True)

    def _version_notes(self) -> list[str]:
        """Release notes only when the running build differs from the last one."""
        try:
            previous = paths.VERSION_FILE.read_text(encoding="utf-8").strip()
        except OSError:
            previous = ""
        try:
            paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
            paths.VERSION_FILE.write_text(paths.APP_VERSION, encoding="utf-8")
        except OSError as exc:
            log.debug("Could not record the running version: %s", exc)
        if previous == paths.APP_VERSION:
            return []
        return changelog.notes(paths.APP_VERSION)

    def announce_startup(self, previous_exit: dict | None = None) -> None:
        """Prove the machine is alive again, including after an outage shutdown."""
        if self.suppress_startup:
            return
        if self.simulate or not self.dispatcher.active:
            return
        if not self.notify_cfg.get("announce_startup", True):
            return
        host = socket.gethostname()
        message = (
            f"{host}: monitoring started (UPSGuard {paths.APP_VERSION}). "
            "Send /status for plugs and state."
        )
        notes = self._version_notes()
        if notes:
            message += (
                f"\n\nWhat's new in {paths.APP_VERSION}:\n"
                + "\n".join(f"- {line}" for line in notes)
            )
        last_exit = session_end.describe_previous_exit(previous_exit)
        if last_exit:
            message += "\n" + last_exit
            if previous_exit and not previous_exit.get("clean"):
                log.warning("Previous run ended without a clean shutdown: %s", last_exit)
        self.dispatcher.send(
            notify_channels.Alert(
                title="UPSGuard is running",
                message=message,
                severity="info",
                event="startup",
            )
        )

    def _on_session_end(self, reason: str) -> None:
        """Windows is ending the session - say goodbye while the network is up."""
        if self._farewell_sent:
            # UPSGuard already announced this (its own shutdown, restart, sleep
            # or logoff) and Windows is only echoing it back as a broadcast.
            log.info("Session end (%s) already announced - no second message", reason)
            return
        if reason == "sleep":
            self.send_farewell("sleep", urgent=True)
        elif reason == "logoff":
            self.send_farewell("logoff", urgent=True)
        else:
            self.send_farewell("windows", urgent=True)

    def _on_session_end_cancelled(self) -> None:
        """The announced shutdown was aborted; a later one must speak again."""
        self._farewell_sent = False

    def maybe_watch_sessions(self) -> None:
        """Alert once when an RDP session connects.

        An active RDP session can make game-streaming helpers spawn in the wrong
        terminal session, which shows up as random stream drops. One info
        message per newly connected session is enough - the owner can then
        /sessions, /rdp disconnect or /streamfix from the phone.
        """
        if not self.rdp_alerts or self.simulate or not self.dispatcher.active:
            return
        now = time.time()
        if now < self._next_session_check:
            return
        self._next_session_check = now + 60.0
        try:
            active = {s["id"]: s for s in actions.active_rdp_sessions()}
        except Exception:  # noqa: BLE001 - a session check must never stop the watcher
            log.debug("RDP session check failed", exc_info=True)
            return
        new_ids = set(active) - self._rdp_watch
        self._rdp_watch = set(active)
        if not new_ids:
            return
        names = ", ".join(
            f"{s['user'] or 'unknown user'} (session {s['id']})"
            for s in active.values()
            if s["id"] in new_ids
        )
        log.warning("RDP session connected: %s", names)
        self.dispatcher.send(
            notify_channels.Alert(
                title="RDP session connected",
                message=(
                    f"{socket.gethostname()}: {names} connected over RDP. "
                    "An active RDP session can break game streaming - "
                    "send /sessions to inspect, /rdp disconnect to close it, "
                    "or /streamfix if streams already drop."
                ),
                severity="info",
                event="rdp",
            )
        )

    def remote_sessions(self) -> str:
        """Human-readable terminal session list for /sessions."""
        sessions = actions.terminal_sessions()
        if not sessions:
            return "Could not read terminal sessions (qwinsta unavailable)."
        lines = ["<b>Terminal sessions</b>"]
        for s in sessions:
            who = notify_channels.escape_html(s["user"] or "-")
            name = notify_channels.escape_html(s["name"] or "(none)")
            lines.append(
                f"• <b>{name}</b> - id {s['id']}, {s['state'] or '?'}, "
                f"{s['kind']}" + (f", user {who}" if s["user"] else "")
            )
        rdp = [s for s in sessions if s["kind"] == "rdp" and s["state"].lower() == "active"]
        if rdp:
            lines.append(
                "\n<b>RDP is connected</b> - it can break game streams. "
                "Tap <b>Fix streams</b> below (or send /rdp fix) to disconnect "
                "RDP and repair helpers in one step."
            )
        return "\n".join(lines)

    def remote_disconnect_rdp(self) -> str:
        """Disconnect all Active RDP sessions for /rdp disconnect."""
        sessions = actions.active_rdp_sessions()
        if not sessions:
            return "No active RDP sessions - nothing to disconnect."
        done, errors = actions.disconnect_rdp_sessions()
        if done and not errors:
            return (
                f"Disconnected {len(done)} RDP session(s) "
                f"(id {', '.join(map(str, done))}). Apps inside keep running; "
                "send /streamfix if streams were misbehaving."
            )
        parts = []
        if done:
            parts.append(f"disconnected id {', '.join(map(str, done))}")
        if errors:
            parts.append("errors: " + "; ".join(errors[:3]))
        return "Partial result - " + "; ".join(parts) + "."

    def _kill_misplaced_helpers(self, helpers: list[dict]) -> str:
        """Kill helpers outside the console session, elevated if needed.

        Tries the scheduled task first (works even when UPSGuard is not
        elevated, once elevated-setup.ps1 has run); falls back to a direct
        kill, which needs UPSGuard itself to be elevated.
        """
        names = ", ".join(
            f"{h['name']} (pid {h['pid']}, session {h['session']})" for h in helpers
        )
        task_report = actions.run_streamfix_task()
        if task_report is not None and task_report not in {"task-trigger-failed", "task-timeout"}:
            after = actions.misplaced_stream_helpers()
            remaining = after.get("helpers") or []
            if not remaining:
                detail = "" if task_report == "none" else f" ({task_report})"
                return f"killed {len(helpers)} misplaced helper(s){detail}: {names}"
            return (
                f"repair task ran but {len(remaining)} helper(s) remain - "
                "run UPSGuard elevated or re-run /rdp fix"
            )
        pids = [h["pid"] for h in helpers if h.get("pid")]
        errors = actions.kill_processes(pids)
        if errors:
            hint = (
                " Direct kill was denied - install the repair task once via the "
                "tray's 'Elevated setup (one-time)' item, or run UPSGuard as admin."
                if any("denied" in e.lower() for e in errors)
                else ""
            )
            return "could not kill helpers: " + "; ".join(errors[:2]) + hint
        return f"killed {len(pids)} misplaced helper(s): {names}"

    def remote_rdp_fix(self) -> str:
        """Full stream repair: disconnect RDP sessions, then kill misplaced helpers.

        Order matters - disconnecting first stops new helpers spawning in the
        RDP session; the helper sweep then removes the orphans (they stay
        misplaced even after the session goes to Disc).
        """
        parts: list[str] = []
        if actions.active_rdp_sessions():
            done, errors = actions.disconnect_rdp_sessions()
            if done:
                parts.append(f"disconnected {len(done)} RDP session(s)")
            if errors:
                parts.append("RDP errors: " + "; ".join(errors[:2]))
        else:
            parts.append("no active RDP sessions")

        report = actions.misplaced_stream_helpers()
        helpers = report.get("helpers") or []
        if report.get("expected") is None:
            parts.append("could not determine the console session - helpers unchecked")
        elif not helpers:
            parts.append("all stream helpers already in the console session")
        else:
            parts.append(self._kill_misplaced_helpers(helpers))
        return "Stream repair done - " + "; ".join(parts) + "."

    @property
    def readonly(self) -> bool:
        """Telegram read-only mode: the bot answers but cannot change anything."""
        return bool((self.config.get("notify") or {}).get("readonly", False))

    def set_readonly(self, enabled: bool) -> None:
        self.config.setdefault("notify", {})["readonly"] = bool(enabled)
        self.save_config()
        log.warning("Telegram read-only mode %s", "enabled" if enabled else "disabled")

    def _link_exec_status(self) -> None:
        """Let /menu read live /run session state from the Telegram channel."""
        if self.remote is None:
            return
        for channel in getattr(self.dispatcher, "channels", []):
            if getattr(channel, "name", "") == "telegram":
                self.remote.exec_status = channel.exec_status
                return

    def remote_exec(self, command: str) -> str:
        """Run a shell command for an open /run session."""
        if self.readonly and not actions.is_readonly_command(command):
            return (
                "<b>Blocked:</b> exec read-only mode is ON - that command is "
                "not on the read-only list (or uses redirection/chaining).\n"
                "Allowed examples: ipconfig, ping, tasklist, netstat, "
                "systeminfo, qwinsta. Send /readonly off to allow writes."
            )
        log.warning("Remote exec via Telegram: %s", command[:200])
        code, output = actions.run_shell(command, timeout=60)
        output = (output or "").strip() or "(no output)"
        if len(output) > 3500:
            output = output[:3500] + "\n… (truncated)"
        return (
            f"<pre>{notify_channels.escape_html(output)}</pre>\n"
            f"<i>exit code {code}</i>"
        )

    def remote_last(self) -> str:
        """How the previous run ended, plus this run's uptime.

        The marker is overwritten at startup, so the previous exit is the copy
        captured in ``run()``; the marker itself carries this run's start time.
        """
        lines = ["<b>Last exit</b>"]
        headline = session_end.describe_previous_exit(self.previous_exit)
        if headline:
            if headline.startswith("Last exit: "):
                headline = headline[len("Last exit: ") :]
            lines.append(notify_channels.escape_html(headline))
        else:
            lines.append("No record yet - it appears after the next restart.")

        marker = session_end.read_exit_marker() or {}
        started = marker.get("started")
        age = session_end.age_seconds(started)
        if age is not None:
            lines.append("")
            lines.append("<b>This run</b>")
            lines.append(
                f"Started {session_end.short_time(started)} "
                f"({uptime_text(age)} ago)."
            )

        queued = notify_channels.pending_spool_count()
        if queued:
            lines.append("")
            lines.append(
                f"<i>{queued} message{'s' if queued != 1 else ''} still queued "
                "for delivery.</i>"
            )
        lines.append("")
        lines.append(f"<i>UPSGuard {paths.APP_VERSION}</i>")
        return "\n".join(lines)

    def remote_streamfix(self) -> str:
        """Kill Sunshine helpers that spawned outside the console session."""
        report = actions.misplaced_stream_helpers()
        helpers = report.get("helpers") or []
        expected = report.get("expected")
        if expected is None:
            return "No console session or sunshine.exe found - cannot tell which session is correct."
        if not helpers:
            extra = ""
            rdp_count = len(actions.active_rdp_sessions())
            if rdp_count:
                extra = (
                    f" Note: {rdp_count} RDP session(s) still active - "
                    "new helpers may spawn there again; /rdp disconnect closes them."
                )
            return "All Sunshine helpers are in the console session - nothing to fix." + extra
        names = ", ".join(
            f"{h['name']} (pid {h['pid']}, session {h['session']})" for h in helpers
        )
        result = self._kill_misplaced_helpers(helpers)
        if result.startswith("killed"):
            return (
                result[0].upper() + result[1:] + ". "
                "They will respawn in the console session on the next stream."
            )
        return f"Found misplaced helpers ({names}) but could not kill them cleanly: {result}."

    def show_countdown_overlay(self, action: str, seconds: int) -> None:
        verb = "Restarting" if action == "restart" else "Shutting down"
        desktop_alert.show(
            time.time() + max(1, int(seconds)),
            title=f"{verb} - remote request",
            message=(
                "Requested from your phone.\n"
                "Press Cancel to abort, or let it run."
            ),
            accent="#b45309",
            on_cancel=self.remote_cancel,
        )

    def show_test_alert(self, seconds: int) -> None:
        """Preview the overlay on demand (e.g. to check a Moonlight stream)."""
        desktop_alert.show(
            time.time() + max(1, int(seconds)),
            title="Test: mains power lost",
            message=(
                "This is how an outage alert will look.\n"
                "Press Cancel to abort the countdown."
            ),
            on_cancel=lambda: self.cancel("cancelled on screen"),
        )
        threading.Timer(float(seconds) + 1.5, desktop_alert.hide).start()

    def reset_online(self) -> None:
        self.state = STATE_ONLINE
        self.failures = 0
        self.deadline = None
        self.started_at = None
        self.shutdown_attempts = 0
        self.save_state()

    def begin_shutdown(self) -> None:
        if not self.timer_enabled:
            log.warning("Auto-shutdown timer is off - refusing to power down")
            desktop_alert.hide()
            self.reset_online()
            return
        self.state = STATE_SHUTTING_DOWN
        self.save_state()
        desktop_alert.hide()
        shutdown_cfg = self.config["shutdown"]

        log.warning(
            "Grace period over - preparing to %s",
            shutdown_cfg["mode"],
        )
        self.announce(
            f"Power did not return. {shutdown_cfg['mode'].capitalize()} starting now.",
            beep=self.notify_cfg["beep_seconds"],
            level="Error",
        )

        for command in shutdown_cfg.get("pre_shutdown_commands") or []:
            actions.run_hook(str(command))

        # Deliver the final alert *before* the network goes away. wait=True so
        # the retries actually happen instead of dying with the process.
        if self.notify_cfg.get("announce_shutdown", True):
            self.dispatcher.send(
                notify_channels.Alert(
                    title="Shutting the PC down now",
                    message=(
                        f"{socket.gethostname()}: power did not come back. "
                        f"Powering down ({shutdown_cfg['mode']}) now. "
                        "Remote access will be unavailable until mains returns."
                    ),
                    severity="critical",
                    event="shutdown",
                ),
                wait=True,
            )

        if self.dry_run:
            log.warning("DRY RUN: would run '%s' now", shutdown_cfg["mode"])
            return

        code = actions.system_shutdown(
            mode=str(shutdown_cfg["mode"]),
            delay_seconds=int(shutdown_cfg["final_grace_seconds"]),
            comment=str(shutdown_cfg.get("comment") or ""),
            force=bool(shutdown_cfg.get("force")),
        )
        if code != 0:
            self.shutdown_attempts += 1
            if self.shutdown_attempts < 3:
                log.error("Windows refused the power action (code %s) - retrying in 60s", code)
                self.state = STATE_COUNTDOWN
                self.deadline = time.time() + 60
                self.save_state()
            else:
                log.critical("Giving up after 3 failed shutdown attempts")
        else:
            log.warning("Power action accepted; waiting for Windows to finish")


# --------------------------------------------------------------------------- #
# CLI
# --------------------------------------------------------------------------- #


def cmd_check(config: dict) -> int:
    plug_cfg = config["plug"]
    hosts = [plug_cfg.get("host") or ""] + list(plug_cfg.get("extra_hosts") or [])
    hosts = [host for host in hosts if host]
    if not hosts:
        print("plug.host is empty. Run: python upsguard.py --discover")
        return 2
    print(
        f"Probing {', '.join(hosts)} "
        f"(ports {plug_cfg['ports']}, ping={plug_cfg['ping_enabled']}) ..."
    )
    group = probe.probe_group(
        hosts=hosts,
        ports=plug_cfg["ports"],
        timeout=float(plug_cfg["timeout_seconds"]),
        ping_enabled=bool(plug_cfg["ping_enabled"]),
        expected_mac=plug_cfg.get("mac"),
        detailed=True,
    )
    for result in group.results:
        print(f"\n  {result.host}")
        print(f"    reachable : {result.reachable}")
        print(f"    tcp open  : {result.tcp_ports_open or 'none'}")
        print(f"    icmp      : {result.ping_ok}")
        print(f"    mac       : {result.mac or 'unknown'}")
        print(f"    identity  : {result.identity or 'n/a'}")
        print(f"    latency   : {result.elapsed_ms} ms")
        if result.note:
            print(f"    note      : {result.note}")
    if group.reachable:
        print("\nVerdict: at least one monitored device is ONLINE (mains power present).")
        return 0
    print("\nVerdict: every monitored device is UNREACHABLE. If mains power is on,")
    print("         check the IP addresses and that the plugs are still on the WiFi.")
    return 1


def cmd_discover(config: dict) -> int:
    addresses = probe.local_ipv4_addresses()
    print(f"Local IPv4: {', '.join(addresses) or 'none found'}")
    print("Scanning /24 subnet(s) for hosts with port 80/443 open ...")
    found = probe.scan_network(ports=config["plug"]["ports"] or [80, 443])
    if not found:
        print("No candidates found. Check that this PC and the plug share a subnet.")
        return 1
    print(f"\n{len(found)} candidate host(s):\n")
    print(f"{'IP':<16} {'PORTS':<10} {'MAC':<18} IDENTITY")
    for entry in found:
        print(
            f"{entry['ip']:<16} {','.join(str(p) for p in entry['ports']):<10} "
            f"{entry.get('mac') or '-':<18} {entry.get('identity') or '-'}"
        )
    print("\nThe plug is the entry whose identity mentions TP-LINK/TP-Link or returned 403.")
    print("Put that address in config.json under plug.host, then run: upsguard.py --check")
    return 0


def cmd_cancel(config: dict) -> int:
    RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
    CANCEL_FILE.write_text(datetime.now().isoformat(timespec="seconds"), encoding="utf-8")
    actions.cancel_pending_shutdown()
    print("Cancel requested. A running UPSGuard will stand down on its next poll.")
    print("Any pending Windows shutdown countdown has also been aborted.")
    return 0


def cmd_status(config: dict) -> int:
    if not STATE_FILE.exists():
        print("No state file - UPSGuard has not run yet.")
        return 0
    payload = json.loads(STATE_FILE.read_text(encoding="utf-8"))
    print(json.dumps(payload, indent=2))
    if payload.get("state") == STATE_COUNTDOWN and payload.get("deadline"):
        left = int(payload["deadline"] - time.time())
        print(f"\nCountdown remaining: {shutdown_delay_text(max(0, left))}")
    return 0


def cmd_autosave(config: dict) -> int:
    print("Enabling editor auto-save (existing settings are backed up):")
    for line in actions.enable_autosave():
        print(f"  {line}")
    print("\nNote: Word/Excel/Notepad++ auto-recover is a per-app setting; see README.")
    return 0


def cmd_test_alert(config: dict, seconds: int = 12) -> int:
    """Preview the full-screen alert exactly as it will appear during an outage."""
    deadline = time.time() + seconds
    print(f"Showing the full-screen alert for {seconds} s. Press Cancel to test that path.")
    desktop_alert.show(
        deadline,
        title="Test: mains power lost",
        message=(
            "This is what you will see when the UPS takes over.\n"
            "Save your work. Press Cancel to abort the shutdown."
        ),
        on_cancel=lambda: print("Cancel button pressed - the real one stops the countdown."),
    )
    try:
        time.sleep(seconds + 1)
    finally:
        desktop_alert.hide()
    print("Alert closed.")
    return 0


def cmd_test_notify(config: dict) -> int:
    dispatcher = notify_channels.Dispatcher(config)
    if not dispatcher.active:
        print("No remote channels are enabled. Configure notify.channels.telegram in config.json.")
        return 2
    alert = notify_channels.Alert(
        title="UPSGuard test alert",
        message=f"{socket.gethostname()}: remote alerts are wired up correctly.",
        severity="info",
        event="test",
    )
    failures = 0
    for channel in dispatcher.channels:
        try:
            ok = channel.send(alert)
        except Exception as exc:  # noqa: BLE001 - report and continue
            ok = False
            print(f"  {channel.name}: error - {exc}")
        else:
            print(f"  {channel.name}: {'delivered' if ok else 'rejected'}")
        if not ok:
            failures += 1
    return 0 if failures == 0 else 1


def cmd_telegram_id(config: dict) -> int:
    """Print the chat ids that have messaged the configured bot."""
    spec = ((config.get("notify") or {}).get("channels") or {}).get("telegram") or {}
    token = spec.get("bot_token")
    if not token:
        print("Set notify.channels.telegram.bot_token in config.json first.")
        return 2
    print("Send a message to your bot in Telegram, then run this again if the list is empty.")
    data = notify_channels._get_json(  # noqa: SLF001 - small internal helper
        f"https://api.telegram.org/bot{token}/getUpdates", timeout=20
    )
    seen: dict[int, str] = {}
    for update in data.get("result", []):
        message = update.get("message") or update.get("channel_post") or {}
        chat = message.get("chat") or {}
        if chat.get("id") is not None:
            seen[int(chat["id"])] = str(
                chat.get("username") or chat.get("first_name") or chat.get("title") or ""
            )
    if not seen:
        print("No chats found yet - message the bot first, then retry.")
        return 1
    for chat_id, name in seen.items():
        print(f"  chat_id: {chat_id}   ({name})")
    print("\nCopy the id into notify.channels.telegram.chat_id")
    return 0


def cmd_set_enabled(enabled: bool) -> int:
    RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
    if enabled:
        try:
            PAUSED_FILE.unlink()
        except OSError:
            pass
        print("Monitoring enabled. A running UPSGuard will pick this up within a few seconds.")
    else:
        PAUSED_FILE.write_text(datetime.now().isoformat(timespec="seconds"), encoding="utf-8")
        print("Monitoring disabled. It stays off until you run: upsguard.py --enable")
        print("A running UPSGuard also cancels any countdown it had started.")
    return 0


def cmd_set_timer(enabled: bool) -> int:
    """Turn the automatic shutdown on or off (alerts keep working either way)."""
    paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
    if enabled:
        try:
            paths.TIMER_OFF_FILE.unlink()
        except FileNotFoundError:
            pass
        print("Auto-shutdown timer enabled.")
    else:
        paths.TIMER_OFF_FILE.write_text(
            datetime.now().isoformat(timespec="seconds"), encoding="utf-8"
        )
        print("Auto-shutdown timer disabled - outages will alert but never power off.")
    print("A running UPSGuard picks this up immediately.")
    return 0


def cmd_set_delay(config: dict, text: str) -> int:
    current = int(config["shutdown"]["delay_seconds"])
    seconds = remote_commands.parse_duration(text, default_minutes=max(1, current // 60))
    config.setdefault("shutdown", {})["delay_seconds"] = seconds
    try:
        paths.CONFIG_FILE.write_text(
            json.dumps(config, indent=2) + "\n", encoding="utf-8"
        )
    except OSError as exc:
        print(f"Could not save {paths.CONFIG_FILE}: {exc}")
        return 1
    print(f"Shutdown delay set to {shutdown_delay_text(seconds)}.")
    print("A running UPSGuard also applies it to the next outage.")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="upsguard",
        description="Detect a mains outage via a smart plug and shut this PC down safely.",
    )
    parser.add_argument("--config", default=str(CONFIG_FILE), help="path to config.json")
    parser.add_argument("--check", action="store_true", help="probe the plug once and exit")
    parser.add_argument("--discover", action="store_true", help="scan the LAN for the plug")
    parser.add_argument("--status", action="store_true", help="show the saved state")
    parser.add_argument("--cancel", action="store_true", help="abort a pending shutdown")
    parser.add_argument("--enable-autosave", action="store_true", help="turn on editor auto-save")
    parser.add_argument("--enable", action="store_true", help="enable monitoring (clears the pause flag)")
    parser.add_argument("--disable", action="store_true", help="disable monitoring until re-enabled")
    parser.add_argument(
        "--timer",
        choices=["on", "off"],
        help="enable/disable automatic shutdown (alerts keep working)",
    )
    parser.add_argument(
        "--delay",
        metavar="TIME",
        help="set the shutdown delay, e.g. 10m, 90s, 600",
    )
    parser.add_argument("--tray", action="store_true", help="run the tray application")
    parser.add_argument(
        "--settings", action="store_true", help="open the settings window"
    )
    parser.add_argument(
        "--test-alert",
        nargs="?",
        const=12,
        type=int,
        metavar="SECONDS",
        help="preview the full-screen outage alert",
    )
    parser.add_argument("--test-notify", action="store_true", help="send a test alert to configured channels")
    parser.add_argument("--telegram-id", action="store_true", help="show chat ids seen by the Telegram bot")
    parser.add_argument(
        "--simulate-outage",
        action="store_true",
        help="pretend the plug is offline and walk through the flow (always a dry run)",
    )
    parser.add_argument(
        "--really-shut-down",
        action="store_true",
        help="allow --simulate-outage to actually power the PC off",
    )
    return parser


_INSTANCE_GUARD = None


def acquire_single_instance() -> bool:
    """Named mutex so two watchers cannot fight over one state file.

    Scoped to the data directory: a development checkout and the installed app
    keep separate state, so they must not block each other.
    """
    global _INSTANCE_GUARD
    if sys.platform != "win32":
        return True
    import ctypes

    kernel32 = ctypes.windll.kernel32
    handle = kernel32.CreateMutexW(None, False, paths.single_instance_name())
    if not handle:
        return True  # cannot protect, but never block the watcher on that
    if kernel32.GetLastError() == 183:  # ERROR_ALREADY_EXISTS
        kernel32.CloseHandle(handle)
        return False
    _INSTANCE_GUARD = handle
    return True


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    paths.ensure_dirs()
    config = load_config(Path(args.config))
    setup_logging(config, echo=True)

    if args.check:
        return cmd_check(config)
    if args.discover:
        return cmd_discover(config)
    if args.cancel:
        return cmd_cancel(config)
    if args.status:
        return cmd_status(config)
    if args.enable_autosave:
        return cmd_autosave(config)
    if args.enable:
        return cmd_set_enabled(True)
    if args.disable:
        return cmd_set_enabled(False)
    if args.timer:
        return cmd_set_timer(args.timer == "on")
    if args.delay:
        return cmd_set_delay(config, args.delay)
    if args.test_alert is not None:
        return cmd_test_alert(config, max(3, int(args.test_alert)))
    if args.test_notify:
        return cmd_test_notify(config)
    if args.telegram_id:
        return cmd_telegram_id(config)
    if args.settings:
        import settings_ui

        settings_ui.open_settings(config, None, block=True, config_path=Path(args.config))
        return 0
    if args.tray:
        import trayapp

        return trayapp.main(argv)

    dry_run = None
    if args.simulate_outage:
        dry_run = not args.really_shut_down

    if not acquire_single_instance():
        log.error("Another UPSGuard instance is already running - exiting")
        return 3

    monitor = Monitor(config, simulate=args.simulate_outage, dry_run=dry_run)
    monitor.config_path = Path(args.config)
    return monitor.run()


if __name__ == "__main__":
    sys.exit(main())
