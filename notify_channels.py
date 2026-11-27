"""Remote notification channels.

A local toast is useless when the PC is being driven over Sunshine from another
city, so outage alerts have to leave the machine. Four transports are provided;
enable any combination in config.json under notify.channels.

Only the standard library is used (urllib + smtplib), which keeps the frozen exe
small and avoids shipping a CA bundle nightmare.
"""

from __future__ import annotations

import json
import logging
import re
import secrets
import smtplib
import socket
import ssl
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from datetime import datetime
from email.message import EmailMessage

import paths
import http_client
import permissions
from telegram_names import fetch_chat_info, name_from_user

log = logging.getLogger("upsguard")

USER_AGENT = "UPSGuard/1.0"

# Commands advertised to Telegram clients (the "Menu" button next to the
# attachment icon). Only single-word commands are allowed by the Bot API;
# multi-word ones like "/rdp disconnect" still work when typed.
BOT_COMMANDS = [
    ("status", "Power, UPS and stream status"),
    ("menu", "Control buttons"),
    ("sessions", "List PC/RDP sessions"),
    ("plugs", "Smart plug states"),
    ("users", "Who may use this bot"),
    ("name", "Rename a plug"),
    ("dnd", "Silence the alarm"),
    ("timer", "Auto-shutdown on/off"),
    ("delay", "Shutdown grace period"),
    ("pause", "Pause outage monitoring"),
    ("resume", "Resume outage monitoring"),
    ("rdp", "RDP session status"),
    ("rdpfix", "Disconnect RDP + repair streams"),
    ("streamfix", "Repair stream helpers"),
    ("audio", "Switch the PC's playback device"),
    ("shutdown", "Power off (asks first)"),
    ("restart", "Reboot (asks first)"),
    ("sleep", "Suspend now (asks first)"),
    ("hibernate", "Hibernate now (asks first)"),
    ("cancel", "Undo a countdown"),
    ("run", "Password-protected shell session"),
    ("readonly", "Block write commands"),
    ("help", "What the bot can do"),
]

EXEC_TTL = 600.0  # seconds a /run session survives without a command


@dataclass
class Alert:
    title: str
    message: str
    severity: str = "warning"  # info | warning | critical
    event: str = "outage"  # outage | restored | shutdown | test
    allow_cancel: bool = False

    def __post_init__(self) -> None:
        # Alert text is plain text: the channel escapes it before sending, and
        # command replies (which do use HTML) never travel as Alerts. A tag that
        # slips in here would reach the phone as a literal "<b>", so drop the
        # common ones instead of showing them.
        for tag in ("b", "i", "u", "s", "code", "pre"):
            for form in (f"<{tag}>", f"</{tag}>"):
                if form in self.title:
                    self.title = self.title.replace(form, "")
                if form in self.message:
                    self.message = self.message.replace(form, "")

    @property
    def text(self) -> str:
        return f"{self.title}\n{self.message}"


def pending_spool_count() -> int:
    """How many alerts are queued waiting for a working connection."""
    spool = paths.RUNTIME_DIR / "outbox.jsonl"
    try:
        return sum(
            1 for line in spool.read_text(encoding="utf-8").splitlines() if line.strip()
        )
    except OSError:
        return 0


def _post_json(url: str, payload: dict, timeout: float = 8.0) -> tuple[int, bytes]:
    body = json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(
        url,
        data=body,
        headers={
            "Content-Type": "application/json",
            "User-Agent": USER_AGENT,
        },
        method="POST",
    )
    with http_client.open_request(request, timeout) as response:
        return response.status, response.read(4096)


def _get_json(url: str, timeout: float = 40.0) -> dict:
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with http_client.open_request(request, timeout) as response:
        return json.loads(response.read(1_000_000).decode("utf-8", "replace"))


# --------------------------------------------------------------------------- #
# Channels
# --------------------------------------------------------------------------- #


# Sent to anyone who is not on the allow-list. The command is ignored first;
# this is only a courtesy (well, a discourtesy) reply.
UNAUTHORIZED_REPLY = (
    "<b>You are not authenticated.</b>\n"
    "This is a private bot - please respectfully fuck off.\n"
    "<i>No action was taken.</i>"
)
REJECT_REPLY_COOLDOWN = 120.0


def display_name(user: dict | None) -> str:
    """'Ada Lovelace (@ada)' from a Telegram user/chat object."""
    return name_from_user(user)


def unauthorized_reply(sender_id=None, sender_name: str = "") -> str:
    """The brush-off, including the sender's own id so it can be allow-listed."""
    text = UNAUTHORIZED_REPLY
    label = escape_html(sender_name) if sender_name else "your account"
    if sender_id is not None:
        text += (
            f"\n<i>{label}: id <code>{escape_html(str(sender_id))}</code> - "
            "quote this to the owner if you think it is a mistake.</i>"
        )
    return text


def _parse_ids(*values) -> set[int]:
    """Numeric Telegram ids from "123456789", "1, 2" or a list of either."""
    ids: set[int] = set()
    for value in values:
        if isinstance(value, (list, tuple, set)):
            ids |= _parse_ids(*value)
            continue
        for part in re.split(r"[,\s]+", str(value or "")):
            try:
                ids.add(int(part))
            except ValueError:
                continue
    return ids


class Channel:
    name = "channel"

    def __init__(self, cfg: dict, timeout: float = 8.0) -> None:
        self.cfg = cfg or {}
        self.timeout = timeout

    def ready(self) -> bool:
        return False

    def send(self, alert: Alert, timeout: float | None = None) -> bool:
        """Deliver one alert. ``timeout`` overrides the channel default."""
        raise NotImplementedError

    def start(self, on_cancel, on_command=None, on_exec=None) -> None:
        """Optional background listener (used for remote cancel buttons)."""

    def stop(self) -> None:
        pass


class TelegramChannel(Channel):
    name = "telegram"

    def __init__(self, cfg: dict, timeout: float = 8.0) -> None:
        super().__init__(cfg, timeout)
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        # Strangers get one "not authenticated" reply per cooldown window, so a
        # spammer cannot turn the bot into their personal echo chamber.
        self._rejected_at: dict[str, float] = {}
        # Only these accounts may command the bot. chat_id is the recipient the
        # alerts go to; owner_id is optional and only matters if you also want a
        # second (e.g. group) chat to be allowed to cancel.
        self.owner_ids = _parse_ids(cfg.get("chat_id"), cfg.get("owner_id"))
        # Extra people allowed to talk to the bot (read-only unless listed in
        # "admins"). Empty by default: the owner is the only account.
        self.allowed_ids = self.owner_ids | _parse_ids(cfg.get("allowed_users"))
        # Who may power the PC off / change settings. chat_id and owner_id stay
        # admins so existing configs keep working.
        self.admin_ids = self.owner_ids | _parse_ids(cfg.get("admins"))
        # /run exec sessions, keyed by sender id: {"chat_id", "state",
        # "deadline", "msg_ids"}. state is "await" (password wanted) or "open".
        self._exec_sessions: dict[str, dict] = {}
        self._on_exec = None

    def ready(self) -> bool:
        return bool(self.cfg.get("bot_token") and self.cfg.get("chat_id"))

    @property
    def _api(self) -> str:
        return f"https://api.telegram.org/bot{self.cfg['bot_token']}"

    def send(self, alert: Alert, timeout: float | None = None) -> bool:
        icon = {"critical": "!!", "warning": "!", "info": "i"}.get(alert.severity, "!")
        text = f"{icon} <b>{escape_html(alert.title)}</b>\n{escape_html(alert.message)}"
        payload: dict = {
            "chat_id": self.cfg["chat_id"],
            "text": text,
            "parse_mode": "HTML",
            # Only real emergencies make a sound on the phone. Startup pings,
            # status replies and confirmations arrive silently.
            "disable_notification": alert.severity != "critical",
        }
        if alert.allow_cancel and self.cfg.get("allow_cancel", True):
            payload["reply_markup"] = {
                "inline_keyboard": [
                    [{"text": "Cancel shutdown", "callback_data": "cancel"}]
                ]
            }
        status, _ = _post_json(
            f"{self._api}/sendMessage", payload, timeout or self.timeout
        )
        return status == 200

    def start(self, on_cancel, on_command=None, on_exec=None) -> None:
        # allow_cancel only controls the Cancel button. Remote commands must keep
        # working even when cancel-from-phone is disabled.
        if self._thread:
            return
        if not self.cfg.get("allow_cancel", True) and on_command is None:
            return
        self._on_exec = on_exec
        self._stop.clear()
        self._thread = threading.Thread(
            target=self._poll,
            args=(on_cancel, on_command),
            daemon=True,
            name="telegram-poll",
        )
        self._thread.start()
        threading.Thread(
            target=self._register_bot_ui, daemon=True, name="telegram-botui"
        ).start()

    def stop(self) -> None:
        self._stop.set()

    def _authorized(self, chat_id, sender_id) -> bool:
        """True only for an allow-listed account/chat.

        A bot is reachable by anyone who learns its username, and a cancel here
        aborts a real shutdown, so this fails closed: an unparsable or missing
        identity never gets through.
        """
        if self.owner_ids:
            ids = (_parse_ids(chat_id), _parse_ids(sender_id))
            if any(candidate & self.owner_ids for candidate in ids):
                return True
        # Explicit people are matched by sender id only, so a guest in a group
        # chat cannot borrow the chat's authorisation. This covers the legacy
        # allowed_users/admins lists and the newer per-user rights in "users".
        if sender_id is not None:
            sender = _parse_ids(sender_id)
            if sender and (
                sender & self.allowed_ids
                or sender & self.admin_ids
                or sender & self._stored_ids()
            ):
                return True
        # Non-numeric chat (e.g. "@my_channel"): compare as text instead.
        configured = str(self.cfg.get("chat_id") or "").strip().lstrip("@").lower()
        return bool(configured) and str(chat_id or "").strip().lstrip("@").lower() == configured

    def _stored_ids(self) -> set[int]:
        """Ids that have an entry in ``telegram.users``, whatever their rights."""
        raw = self.cfg.get("users") or {}
        if not isinstance(raw, dict):
            return set()
        found: set[int] = set()
        for key in raw:
            found |= _parse_ids(key)
        return found

    def is_admin(self, chat_id, sender_id) -> bool:
        """Owner-level rights: power actions, timer, delay, pause/resume."""
        if not self._authorized(chat_id, sender_id):
            return False
        sender = _parse_ids(sender_id)
        if sender:
            return bool(sender & self.admin_ids)
        # No sender id (channel post): fall back to the chat id.
        return bool(_parse_ids(chat_id) & self.admin_ids)

    def is_owner(self, chat_id, sender_id) -> bool:
        """True only for the configured owner, never for a chat-mate.

        A group chat can be the owner's chat, so the sender id is checked
        first: being able to post in the owner's chat must not grant owner
        rights such as adding people.
        """
        sender = _parse_ids(sender_id)
        if sender:
            return bool(sender & self.owner_ids)
        return bool(_parse_ids(chat_id) & self.owner_ids)

    def _granted(self, user_id: int) -> frozenset[str]:
        """Rights stored for one Telegram id in ``telegram.users``."""
        raw = self.cfg.get("users") or {}
        if not isinstance(raw, dict):
            return frozenset()
        found: set[str] = set()
        for key, value in raw.items():
            try:
                same = int(key) == int(user_id)
            except (TypeError, ValueError):
                same = str(key).strip() == str(user_id).strip()
            if same:
                found |= permissions.normalize(value)
        return frozenset(found)

    def user_perms(self, chat_id, sender_id) -> frozenset[str]:
        """Everything this sender may do right now.

        Read from ``self.cfg`` on every message - not cached at start-up - so
        ``/users allow`` takes effect immediately, without restarting the bot.
        """
        if not self._authorized(chat_id, sender_id):
            return frozenset()
        if self.is_owner(chat_id, sender_id):
            return permissions.ALL
        sender = _parse_ids(sender_id)
        if not sender:
            return frozenset()
        granted: set[str] = set()
        for user_id in sender:
            granted |= self._granted(user_id)
        # Upgrade compatibility: allowed_users means view, admins meant all.
        if sender & self.allowed_ids:
            granted |= permissions.DEFAULT
        if sender & self.admin_ids:
            granted |= permissions.ALL
        return frozenset(granted)

    def _should_reply_to_rejection(self, sender_id) -> bool:
        """Rate-limit the brush-off so a stranger cannot make the bot spam."""
        key = str(sender_id if sender_id is not None else "unknown")
        now = time.time()
        last = self._rejected_at.get(key, 0.0)
        if now - last < REJECT_REPLY_COOLDOWN:
            return False
        self._rejected_at[key] = now
        if len(self._rejected_at) > 200:
            cutoff = now - REJECT_REPLY_COOLDOWN
            self._rejected_at = {
                name: seen for name, seen in self._rejected_at.items() if seen > cutoff
            }
        return True

    def _prime_offset(self) -> int | None:
        """Discard commands that arrived before this run started.

        Telegram keeps unconfirmed updates for 24 h. Without this, a "cancel"
        tapped while the app was closed is replayed on the next start - and if
        that replay lands during a genuine countdown it would abort a real
        shutdown.
        """
        try:
            data = _get_json(f"{self._api}/getUpdates?offset=-1&timeout=0", timeout=self.timeout)
        except Exception as exc:  # noqa: BLE001 - offline is fine, just start normally
            log.debug("Could not prime the Telegram offset: %s", exc)
            return None
        updates = data.get("result") or []
        if not updates:
            return None
        try:
            return int(updates[-1]["update_id"]) + 1
        except (KeyError, TypeError, ValueError):
            return None

    def _poll(self, on_cancel, on_command=None) -> None:
        offset: int | None = self._prime_offset()
        log.info(
            "Telegram listener started (owner: %s, other people: %s, commands: %s)",
            sorted(self.owner_ids),
            sorted(self.allowed_ids - self.owner_ids),
            "on" if on_command is not None else "off",
        )
        while not self._stop.is_set():
            url = f"{self._api}/getUpdates?timeout=25"
            if offset is not None:
                url += f"&offset={offset}"
            try:
                data = _get_json(url, timeout=self.timeout + 30)
            except Exception as exc:  # noqa: BLE001 - network flakiness is expected
                log.debug("Telegram poll failed: %s", exc)
                self._stop.wait(10)
                continue

            for update in data.get("result", []):
                offset = int(update.get("update_id", 0)) + 1
                message = update.get("message") or {}
                callback = update.get("callback_query") or {}
                source = callback.get("message") or {}
                chat_id = (message.get("chat") or source.get("chat") or {}).get("id")
                sender = message.get("from") or callback.get("from") or {}
                sender_id = sender.get("id")
                sender_name = display_name(sender)

                if not self._authorized(chat_id, sender_id):
                    log.warning(
                        "Ignored a Telegram command from an unauthorised account "
                        "(chat=%s user=%s name=%s)",
                        chat_id,
                        sender_id,
                        sender_name or "?",
                    )
                    self._answer_callback(
                        callback.get("id"), "This is a private bot - not authenticated"
                    )
                    if chat_id is not None and self._should_reply_to_rejection(sender_id):
                        try:
                            self.send_text(
                                unauthorized_reply(sender_id, sender_name), chat_id=chat_id
                            )
                        except Exception:  # noqa: BLE001 - never kill the listener
                            log.debug("Could not send the rejection reply", exc_info=True)
                    continue

                text = (message.get("text") or "").strip()
                callback_data = str(callback.get("data") or "")
                admin = self.is_admin(chat_id, sender_id)
                owner = self.is_owner(chat_id, sender_id)
                perms = self.user_perms(chat_id, sender_id)

                # An open /run session owns plain (non-slash) text first, so a
                # password or a shell command is never mistaken for "cancel".
                if not callback_data and self._exec_incoming(
                    text,
                    chat_id=chat_id,
                    sender_id=sender_id,
                    admin=admin,
                    perms=perms,
                ):
                    continue

                # Inline buttons from exec-session messages (open/lock/cancel).
                if callback_data.startswith("exec:"):
                    self._exec_callback(
                        callback_data,
                        chat_id=chat_id,
                        sender_id=sender_id,
                        admin=admin,
                        perms=perms,
                    )
                    self._answer_callback(callback.get("id"), "OK")
                    continue

                if callback_data == "cancel" or text.lower() in {"cancel", "stop"}:
                    if not self.cfg.get("allow_cancel", True):
                        self._answer_callback(callback.get("id"), "Cancel from the phone is off")
                        self.send_text(
                            "Cancel from the phone is disabled in settings. "
                            "Use the Cancel button on the PC.",
                            chat_id=chat_id,
                        )
                        continue
                    if "power" not in perms:
                        self.send_text(
                            "You do not have the power right, so you cannot "
                            "cancel. Use /status to see what is happening.",
                            chat_id=chat_id,
                        )
                        continue
                    self._answer_callback(callback.get("id"), "Cancelling shutdown")
                    log.warning(
                        "Remote cancel received via Telegram %s",
                        "button" if callback_data else "message",
                    )
                    on_cancel()
                    continue

                # Everything else is a command: /status, /shutdown, or a button
                # from a previous confirmation (cmd:yes:<token>).
                if callback_data or text.startswith("/"):
                    if on_command is None:
                        self._answer_callback(callback.get("id"), "Remote commands are off")
                        continue
                    log.info(
                        "Remote command from %s (%s): %s",
                        sender_name or "?",
                        sender_id,
                        (callback_data or text)[:80],
                    )
                    self._dispatch_command(
                        callback_data or text,
                        on_command,
                        chat_id,
                        sender_id,
                        admin,
                        sender_name,
                        perms=perms,
                        owner=owner,
                    )
                    self._answer_callback(callback.get("id"), "OK")
            self._exec_expire()

    def _dispatch_command(
        self,
        raw: str,
        on_command,
        chat_id=None,
        sender_id=None,
        admin: bool = True,
        sender_name: str = "",
        perms: frozenset[str] | None = None,
        owner: bool = False,
    ) -> None:
        try:
            reply = on_command(
                raw,
                sender_id=sender_id,
                admin=admin,
                sender_name=sender_name,
                perms=perms,
                owner=owner,
            )
        except Exception:  # noqa: BLE001 - a bad command must not stop the listener
            log.exception("Remote command handler failed")
            reply = "Command failed - see the UPSGuard log on the PC."
        if reply is None:
            return
        text = getattr(reply, "text", None) or str(reply)
        buttons = getattr(reply, "buttons", None)
        try:
            if not self.send_text(text, buttons, chat_id=chat_id):
                log.warning("Telegram rejected the reply to a remote command")
        except Exception:  # noqa: BLE001 - a failed reply must not kill the listener
            log.exception("Could not deliver a reply to a remote command")

    def send_text(self, text: str, buttons=None, chat_id=None) -> bool:
        """Send a plain (HTML) message, optionally with buttons.

        Replies go back to the chat that asked, so a guest's `/status` is not
        broadcast into the owner's private chat.
        """
        return (
            self._send_text_id(text, buttons=buttons, chat_id=chat_id) is not None
        )

    def _send_text_id(self, text: str, buttons=None, chat_id=None) -> int | None:
        """Like send_text but returns the new message_id (for later deletion)."""
        payload: dict = {
            "chat_id": chat_id if chat_id is not None else self.cfg["chat_id"],
            "text": text,
            "parse_mode": "HTML",
            # This is a direct answer to something the owner just did, so it
            # should notify like any other chat message.
            "disable_notification": False,
        }
        if buttons:
            payload["reply_markup"] = {
                "inline_keyboard": [
                    [{"text": label, "callback_data": data} for label, data in row]
                    for row in buttons
                ]
            }
        status, body = http_client.with_retries(
            lambda: _post_json(f"{self._api}/sendMessage", payload, self.timeout),
            attempts=3,
            delay=0.8,
            label="Telegram reply",
        )
        if status != 200:
            return None
        try:
            return int((json.loads(body).get("result") or {}).get("message_id"))
        except (ValueError, TypeError, AttributeError):
            # Delivered but the id is unknown - still a success for send_text.
            return -1

    def delete_message(self, chat_id, message_id) -> bool:
        """Delete one of the bot's own messages. User messages cannot be deleted."""
        try:
            status, _ = _post_json(
                f"{self._api}/deleteMessage",
                {"chat_id": chat_id, "message_id": int(message_id)},
                self.timeout,
            )
            return status == 200
        except Exception:  # noqa: BLE001 - cleanup must never break the listener
            return False

    # -- /run exec sessions ------------------------------------------------- #

    def _register_bot_ui(self) -> None:
        """Publish the command list + chat menu button (the icon beside attach)."""
        try:
            _post_json(
                f"{self._api}/setMyCommands",
                {
                    "commands": [
                        {"command": cmd, "description": desc}
                        for cmd, desc in BOT_COMMANDS
                    ]
                },
                self.timeout,
            )
            _post_json(
                f"{self._api}/setChatMenuButton",
                {"menu_button": {"type": "commands"}},
                self.timeout,
            )
        except Exception:  # noqa: BLE001 - cosmetic, never fatal
            log.debug("Could not register the Telegram bot menu", exc_info=True)

    @staticmethod
    def _is_elevated() -> bool:
        try:
            import ctypes

            return bool(ctypes.windll.shell32.IsUserAnAdmin())
        except Exception:  # noqa: BLE001 - non-Windows or odd build
            return False

    def exec_status(self) -> str:
        """Return "off", "on" or "admin" for the /menu dashboard tile."""
        level = "off"
        for sess in self._exec_sessions.values():
            lvl = sess.get("level", "user")
            if lvl == "admin":
                return "admin"
            level = "on"
        return level

    def _exec_key(self, sender_id, chat_id) -> str:
        return str(sender_id if sender_id is not None else chat_id)

    def _exec_send(self, sess: dict, text: str) -> None:
        """Reply inside a session, track the id, and offer a close/cancel button."""
        if sess["state"] == "await":
            buttons = [[("Cancel", "exec:cancel")]]
        elif sess["state"] == "open":
            buttons = [[("Close session", "exec:lock")]]
        else:
            buttons = None
        mid = self._send_text_id(text, buttons=buttons, chat_id=sess["chat_id"])
        if mid is not None and mid > 0:
            sess["msg_ids"].append(mid)

    def _exec_callback(
        self,
        data: str,
        chat_id=None,
        sender_id=None,
        admin: bool = True,
        perms: frozenset[str] | None = None,
    ) -> None:
        """Handle exec:open / exec:toggle / exec:lock / exec:cancel buttons."""
        key = self._exec_key(sender_id, chat_id)
        sess = self._exec_sessions.get(key)
        if perms is not None and "exec" not in perms:
            if sess is not None:
                self._exec_close(key, "Exec rights were removed - session closed and wiped.")
            else:
                self.send_text(permissions.denied("exec"), chat_id=chat_id)
            return
        action = data.split(":", 1)[1] if ":" in data else ""
        if action == "lock":
            if sess is not None:
                self._exec_close(key, "Exec session closed - wiped.")
            else:
                self.send_text("No exec session is open.", chat_id=chat_id)
        elif action == "cancel":
            if sess is not None and sess["state"] == "await":
                self._exec_close(key, "Exec session cancelled.")
        elif action in {"open", "openadmin", "toggle"}:
            if action == "toggle":
                if sess is not None and sess["state"] == "open":
                    self._exec_close(key, "Exec session closed - wiped.")
                    return
                if sess is not None:
                    self._exec_send(sess, "Still waiting for the exec password.")
                    return
                action = "open"
            self._exec_run_command(
                "admin" if action == "openadmin" else "",
                sess,
                key,
                chat_id,
                sender_id,
                admin,
            )

    def _exec_close(self, key: str, note: str) -> None:
        """End a session: delete every bot message it produced, then say so."""
        sess = self._exec_sessions.pop(key, None)
        if sess is None:
            return
        for mid in sess.get("msg_ids") or []:
            self.delete_message(sess["chat_id"], mid)
        try:
            self.send_text(note, chat_id=sess["chat_id"])
        except Exception:  # noqa: BLE001
            log.debug("Could not send the exec-session closing note", exc_info=True)

    def _exec_expire(self) -> None:
        now = time.time()
        for key in [
            k for k, s in self._exec_sessions.items() if now > s["deadline"]
        ]:
            self._exec_close(key, "Exec session expired after 10 min idle - wiped.")

    def _exec_password_ok(self, level: str, attempt: str) -> bool:
        field = (
            "exec_admin_password" if level == "admin" else "exec_password"
        )
        expected = str(self.cfg.get(field) or "")
        return bool(expected) and secrets.compare_digest(
            (attempt or "").strip(), expected
        )

    def _exec_incoming(
        self,
        text: str,
        chat_id=None,
        sender_id=None,
        admin: bool = True,
        perms: frozenset[str] | None = None,
    ) -> bool:
        """Consume a message for an exec session. True = handled, stop here.

        Slash commands other than /run are left for the normal dispatcher so
        /status etc. keep working mid-session.
        """
        if not text:
            return False
        key = self._exec_key(sender_id, chat_id)
        sess = self._exec_sessions.get(key)
        if perms is not None and "exec" not in perms:
            if sess is not None:
                self._exec_close(
                    key, "Exec rights were removed - session closed and wiped."
                )
                return True
            return False
        low = text.strip().lower()

        parts = low.split()
        if parts and parts[0] == "/run":
            return self._exec_run_command(
                " ".join(parts[1:]), sess, key, chat_id, sender_id, admin
            )
        if text.lstrip().startswith("/"):
            return False  # ordinary command - normal dispatch handles it
        if sess is None:
            return False

        if sess["state"] == "await":
            level = sess["level"]
            if self._exec_password_ok(level, text):
                sess["state"] = "open"
                sess["deadline"] = time.time() + EXEC_TTL
                scope = "admin (elevated)" if level == "admin" else "user"
                self._exec_send(
                    sess,
                    f"<b>Exec session open</b> ({scope} rights).\n"
                    "Send shell commands as plain messages - they run as "
                    + ("an elevated" if level == "admin" else "the UPSGuard user")
                    + " account. Type <code>lock</code> to close and wipe this "
                    "chat. Auto-closes after 10 min idle.",
                )
            else:
                self._exec_close(key, "Wrong exec password - session closed and wiped.")
            return True

        # state == "open": every plain message is a shell command
        sess["deadline"] = time.time() + EXEC_TTL
        if low in {"lock", "exit", "done", "close", "logout"}:
            self._exec_close(key, "Exec session closed - wiped.")
            return True
        try:
            output = self._on_exec(text) if self._on_exec else "Exec is not wired up."
        except Exception:  # noqa: BLE001 - never kill the listener on a bad command
            log.exception("Exec command failed")
            output = "Command failed - see the UPSGuard log on the PC."
        self._exec_send(sess, output)
        return True

    def _exec_run_command(
        self, arg: str, sess, key: str, chat_id, sender_id, admin: bool
    ) -> bool:
        arg = (arg or "").strip().lower()
        if arg in {"lock", "close", "exit", "done", "off"}:
            if sess is not None:
                self._exec_close(key, "Exec session closed - wiped.")
            else:
                self.send_text("No exec session is open.", chat_id=chat_id)
            return True

        if arg not in {"", "admin"}:
            self.send_text(
                "Usage: <code>/run</code> for a user-level session or "
                "<code>/run admin</code> for an elevated one, "
                "<code>/run lock</code> to close.",
                chat_id=chat_id,
            )
            return True

        level = "admin" if arg == "admin" else "user"
        if sess is not None and sess["state"] == "await" and sess["level"] == level:
            sess["deadline"] = time.time() + EXEC_TTL
            self._exec_send(sess, "Still waiting for the exec password.")
            return True
        if sess is not None and sess["state"] == "await":
            # Asking for the other level replaces the pending prompt.
            self._exec_close(key, "Exec session closed - wiped.")
            sess = None
        if sess is not None:
            self.send_text(
                "An exec session is already open - send commands as plain "
                "messages, or type <code>lock</code> to close it.",
                chat_id=chat_id,
            )
            return True
        if not admin:
            self.send_text("Only the owner can open an exec session.", chat_id=chat_id)
            return True
        field = (
            "exec_admin_password" if level == "admin" else "exec_password"
        )
        if not str(self.cfg.get(field) or ""):
            self.send_text(
                "Exec sessions are disabled - set the exec password in "
                "UPSGuard settings (Alerts > Telegram).",
                chat_id=chat_id,
            )
            return True
        if level == "admin" and not self._is_elevated():
            self.send_text(
                "Admin exec needs UPSGuard itself to run elevated "
                "(e.g. as a service or 'Run as administrator'). It is not "
                "elevated right now, so /run admin is unavailable.",
                chat_id=chat_id,
            )
            return True

        sess = {
            "chat_id": chat_id,
            "state": "await",
            "level": level,
            "deadline": time.time() + EXEC_TTL,
            "msg_ids": [],
        }
        self._exec_sessions[key] = sess
        hint = (
            "<b>Admin exec session</b>\nSend the <b>admin</b> exec password. "
            if level == "admin"
            else "<b>Exec session</b>\nSend the exec password. "
        )
        self._exec_send(
            sess,
            hint
            + "Commands run with UPSGuard's own rights. Wrong password closes "
            "the session. Auto-expires in 10 min.",
        )
        return True

    def _answer_callback(self, callback_id: str | None, text: str = "OK") -> None:
        if not callback_id:
            return
        try:
            _get_json(
                f"{self._api}/answerCallbackQuery?callback_query_id={callback_id}"
                f"&text={urllib.parse.quote(text)}",
                timeout=self.timeout,
            )
        except Exception:  # noqa: BLE001
            pass


class NtfyChannel(Channel):
    """ntfy.sh (or a self-hosted ntfy) - works without an account."""

    name = "ntfy"

    def ready(self) -> bool:
        return bool(self.cfg.get("topic"))

    def send(self, alert: Alert, timeout: float | None = None) -> bool:
        server = (self.cfg.get("server") or "https://ntfy.sh").rstrip("/")
        priority = 5 if alert.severity == "critical" else (
            4 if alert.severity == "warning" else 3
        )
        payload = {
            "topic": self.cfg["topic"],
            "title": alert.title,
            "message": alert.message,
            "priority": int(self.cfg.get("priority", priority)),
            "tags": (
                ["electric_plug"] if alert.event == "outage"
                else ["warning"] if alert.event == "warning"
                else ["white_check_mark"]
            ),
        }
        status, _ = _post_json(server, payload, timeout or self.timeout)
        return 200 <= status < 300


class WebhookChannel(Channel):
    """Discord, Slack or a generic JSON endpoint."""

    name = "webhook"

    def ready(self) -> bool:
        return bool(self.cfg.get("url"))

    def send(self, alert: Alert, timeout: float | None = None) -> bool:
        fmt = (self.cfg.get("format") or "discord").lower()
        host = socket.gethostname()
        if fmt == "discord":
            payload = {"content": f"**{alert.title}**\n{alert.message}", "username": "UPSGuard"}
        elif fmt == "slack":
            payload = {"text": f"*{alert.title}*\n{alert.message}"}
        else:
            payload = {
                "host": host,
                "title": alert.title,
                "message": alert.message,
                "severity": alert.severity,
                "event": alert.event,
                "timestamp": datetime.now().isoformat(timespec="seconds"),
            }
        status, _ = _post_json(self.cfg["url"], payload, timeout or self.timeout)
        return 200 <= status < 300


class EmailChannel(Channel):
    name = "email"

    def ready(self) -> bool:
        return bool(self.cfg.get("host") and self.cfg.get("to"))

    def send(self, alert: Alert, timeout: float | None = None) -> bool:
        message = EmailMessage()
        budget = (timeout or self.timeout) + 7
        message["Subject"] = f"[UPSGuard] {alert.title}"
        message["From"] = self.cfg.get("from") or self.cfg.get("username") or ""
        message["To"] = self.cfg["to"]
        message.set_content(f"{alert.message}\n\nHost: {socket.gethostname()}\nTime: {datetime.now()}")

        host = self.cfg["host"]
        port = int(self.cfg.get("port", 587))
        context = ssl.create_default_context()
        if self.cfg.get("ssl", False):
            client = smtplib.SMTP_SSL(host, port, timeout=budget, context=context)
        else:
            client = smtplib.SMTP(host, port, timeout=budget)
        with client:
            if self.cfg.get("starttls", True) and not self.cfg.get("ssl", False):
                client.starttls(context=context)
            if self.cfg.get("username"):
                client.login(self.cfg["username"], self.cfg.get("password", ""))
            client.send_message(message)
        return True


CHANNEL_TYPES = {
    "telegram": TelegramChannel,
    "ntfy": NtfyChannel,
    "webhook": WebhookChannel,
    "email": EmailChannel,
}


def escape_html(text: str) -> str:
    return (
        str(text)
        .replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
    )


# --------------------------------------------------------------------------- #
# Dispatcher
# --------------------------------------------------------------------------- #


class Dispatcher:
    """Fan an alert out to every configured channel, with retries."""

    def __init__(self, config: dict) -> None:
        notify = (config.get("notify") or {})
        self.timeout = float(notify.get("timeout_seconds", 8))
        self.retries = max(1, int(notify.get("retries", 3)))
        self.channels: list[Channel] = []
        # Serialises reads/rewrites of the outbox between the shutdown path and
        # the startup flush.
        self._spool_lock = threading.Lock()

        for key, spec in (notify.get("channels") or {}).items():
            if not isinstance(spec, dict) or not spec.get("enabled"):
                continue
            factory = CHANNEL_TYPES.get(key)
            if factory is None:
                log.warning("Unknown notification channel %r", key)
                continue
            channel = factory(spec, self.timeout)
            if not channel.ready():
                log.warning("Channel %s is enabled but not fully configured", key)
                continue
            self.channels.append(channel)

        if self.channels:
            log.info(
                "Remote alerts via: %s", ", ".join(channel.name for channel in self.channels)
            )

    @property
    def active(self) -> bool:
        return bool(self.channels)

    def start(self, on_cancel, on_command=None, on_exec=None) -> None:
        for channel in self.channels:
            channel.start(on_cancel, on_command, on_exec)

    def stop(self) -> None:
        for channel in self.channels:
            channel.stop()

    def send(self, alert: Alert, wait: bool = False) -> None:
        if not self.channels:
            return
        if wait:
            self._send_all(alert)
        else:
            threading.Thread(
                target=self._send_all, args=(alert,), daemon=True, name="alert-send"
            ).start()

    def send_now(self, alert: Alert, budget: float = 3.0) -> bool:
        """Deliver before the process dies (shutdown path).

        Windows kills this process moments after the session-end window
        procedure returns, so the message has to be sent *inside* that call; a
        background thread gets cut off mid-request, which is why farewells for
        Start-menu shutdowns never arrived.

        Every attempt is queued in the outbox first. If the process is killed
        anyway - slow link, tiny shutdown deadline - the next start delivers it
        as a "Late alert" instead of losing it.
        """
        if not self.channels:
            return False
        deadline = time.monotonic() + max(0.5, float(budget))
        delivered = False
        for channel in list(self.channels):
            entry_id = self._spool(alert, channel.name)
            left = deadline - time.monotonic()
            if left <= 0.2:
                log.warning(
                    "No time left to report the shutdown via %s - queued for next start",
                    channel.name,
                )
                continue
            try:
                ok = channel.send(alert, timeout=min(left, 2.5))
            except Exception as exc:  # noqa: BLE001 - the queue is the fallback
                log.warning("%s failed during shutdown: %s", channel.name, exc)
                ok = False
            if ok:
                log.info("Alert %r delivered via %s", alert.event, channel.name)
                delivered = True
                if entry_id:
                    self._unspool(entry_id)
            else:
                log.error(
                    "Alert %r not delivered via %s - queued for next start",
                    alert.event,
                    channel.name,
                )
        return delivered

    def _send_all(self, alert: Alert) -> None:
        for channel in self.channels:
            self._deliver(channel, alert)

    def _deliver(self, channel: Channel, alert: Alert) -> None:
        for attempt in range(1, self.retries + 1):
            try:
                if channel.send(alert):
                    log.info("Alert %r delivered via %s", alert.event, channel.name)
                    return
                log.warning("%s rejected alert (attempt %s)", channel.name, attempt)
            except Exception as exc:  # noqa: BLE001 - one channel must not block others
                log.warning("%s failed (attempt %s): %s", channel.name, attempt, exc)
            if attempt < self.retries:
                time.sleep(min(2 ** attempt, 10))
        log.error("Alert %r could not be delivered via %s", alert.event, channel.name)
        self._spool(alert, channel.name)

    def _spool(self, alert: Alert, channel: str) -> str | None:
        """Queue an alert so it can be retried after the network returns.

        Returns the entry id, which ``_unspool`` uses to delete exactly this
        entry once it has been delivered.
        """
        entry_id = secrets.token_hex(8)
        try:
            paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
            entry = {
                "id": entry_id,
                "channel": channel,
                "title": alert.title,
                "message": alert.message,
                "severity": alert.severity,
                "event": alert.event,
                "queued_at": datetime.now().isoformat(timespec="seconds"),
            }
            with self._spool_lock:
                with (paths.RUNTIME_DIR / "outbox.jsonl").open(
                    "a", encoding="utf-8"
                ) as handle:
                    handle.write(json.dumps(entry) + "\n")
        except OSError as exc:
            log.warning("Could not spool alert: %s", exc)
            return None
        return entry_id

    def _unspool(self, entry_id: str) -> None:
        """Drop one delivered entry, leaving any other queued alerts alone."""
        spool = paths.RUNTIME_DIR / "outbox.jsonl"
        with self._spool_lock:
            try:
                lines = spool.read_text(encoding="utf-8").splitlines()
            except OSError:
                return
            remaining = []
            for line in lines:
                try:
                    entry = json.loads(line)
                except json.JSONDecodeError:
                    continue
                if entry.get("id") != entry_id:
                    remaining.append(line)
            try:
                if remaining:
                    spool.write_text("\n".join(remaining) + "\n", encoding="utf-8")
                else:
                    spool.unlink()
            except OSError as exc:
                log.warning("Could not update the outbox: %s", exc)

    def flush_spool(self) -> int:
        """Try to deliver alerts left over from a previous run."""
        spool = paths.RUNTIME_DIR / "outbox.jsonl"
        if not spool.exists() or not self.channels:
            return 0
        sent = 0
        with self._spool_lock:
            try:
                lines = spool.read_text(encoding="utf-8").splitlines()
            except OSError:
                return 0
        remaining: list[str] = []
        delivered: set[str] = set()
        for line in lines:
            try:
                entry = json.loads(line)
            except json.JSONDecodeError:
                continue
            alert = Alert(
                title=f"Late alert: {entry.get('title', '')}",
                message=entry.get("message", ""),
                severity=entry.get("severity", "warning"),
                event=entry.get("event", "outage"),
            )
            channel = next(
                (c for c in self.channels if c.name == entry.get("channel")),
                self.channels[0],
            )
            try:
                if channel.send(alert):
                    sent += 1
                    delivered.add(line)
                    continue
            except Exception:  # noqa: BLE001
                pass
            remaining.append(line)
        # Remove only the lines that were delivered, so an entry queued while
        # this flush was running (a new shutdown) is not thrown away with it.
        with self._spool_lock:
            try:
                current = (
                    spool.read_text(encoding="utf-8").splitlines()
                    if spool.exists()
                    else []
                )
            except OSError:
                current = remaining
            kept = [line for line in current if line not in delivered]
            try:
                if kept:
                    spool.write_text("\n".join(kept) + "\n", encoding="utf-8")
                elif spool.exists():
                    spool.unlink()
            except OSError:
                pass
        if sent:
            log.info("Delivered %s spooled alert(s)", sent)
        return sent
