"""Behaviour tests for /run exec sessions in TelegramChannel (no network).

    python tools/test_exec_session.py
"""

from __future__ import annotations

import logging
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import notify_channels  # noqa: E402

logging.disable(logging.CRITICAL)

failures: list[str] = []


def check(label: str, ok: bool, detail: str = "") -> None:
    if ok:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}{' - ' + detail if detail else ''}")
        failures.append(label)


class FakeTelegram(notify_channels.TelegramChannel):
    """TelegramChannel with the network edges replaced by recorders."""

    def __init__(self, cfg: dict) -> None:
        super().__init__(cfg)
        self.sent: list[str] = []
        self.deleted: list[int] = []
        self.execed: list[str] = []
        self._next_id = 100

    def _send_text_id(self, text, buttons=None, chat_id=None):
        self._next_id += 1
        self.sent.append(text)
        return self._next_id

    def delete_message(self, chat_id, message_id) -> bool:
        self.deleted.append(message_id)
        return True

    def exec(self, command: str) -> str:
        self.execed.append(command)
        return f"<pre>ran: {command}</pre>"


def make(cfg_extra=None) -> FakeTelegram:
    cfg = {"chat_id": "1", "exec_password": "pw123", "exec_admin_password": ""}
    cfg.update(cfg_extra or {})
    tg = FakeTelegram(cfg)
    tg._on_exec = tg.exec
    return tg


def incoming(tg, text, sender=42, admin=True):
    return tg._exec_incoming(text, chat_id=1, sender_id=sender, admin=admin)


def main() -> int:
    print("/run session lifecycle")
    tg = make()
    check("plain text ignored without a session", incoming(tg, "hello") is False)
    check("slash commands pass through", incoming(tg, "/status") is False)
    check("/run opens the password prompt", incoming(tg, "/run") is True)
    check("prompt was sent", any("password" in s.lower() for s in tg.sent))
    sess = tg._exec_sessions["42"]
    check("session awaits the password", sess["state"] == "await")

    check("wrong password is consumed", incoming(tg, "nope") is True)
    check("wrong password closes the session", "42" not in tg._exec_sessions)
    check("prompt message was deleted", tg.deleted == [101], str(tg.deleted))
    check("closing note sent", "Wrong exec password" in tg.sent[-1])

    tg = make()
    incoming(tg, "/run")
    check("right password opens the session", incoming(tg, "pw123") is True)
    sess = tg._exec_sessions["42"]
    check("state is open", sess["state"] == "open")
    check("open confirmation sent", "Exec session open" in tg.sent[-1])

    check("shell command runs", incoming(tg, "ipconfig") is True)
    check("command reached the exec callback", tg.execed == ["ipconfig"])
    check("output was sent", "ran: ipconfig" in tg.sent[-1])
    check("output id tracked for wiping", sess["msg_ids"] == [101, 102, 103], str(sess["msg_ids"]))

    check("lock closes the session", incoming(tg, "lock") is True)
    check("session removed", "42" not in tg._exec_sessions)
    check("all session messages deleted", sorted(tg.deleted) == [101, 102, 103], str(tg.deleted))
    check("close note sent", "closed" in tg.sent[-1].lower())

    print("\nidle expiry")
    tg = make()
    incoming(tg, "/run")
    incoming(tg, "pw123")
    tg._exec_sessions["42"]["deadline"] = time.time() - 1
    tg._exec_expire()
    check("expired session removed", "42" not in tg._exec_sessions)
    check("expired messages deleted", len(tg.deleted) >= 2, str(tg.deleted))
    check("expiry note sent", "expired" in tg.sent[-1].lower())

    print("\nactivity refreshes the deadline")
    tg = make()
    incoming(tg, "/run")
    incoming(tg, "pw123")
    sess = tg._exec_sessions["42"]
    sess["deadline"] = time.time() + 60
    incoming(tg, "dir")
    check("deadline pushed forward", sess["deadline"] > time.time() + 500)

    print("\npassword is per-session, not per-command")
    tg = make()
    incoming(tg, "/run")
    incoming(tg, "pw123")
    incoming(tg, "hostname")
    incoming(tg, "ver")
    check("two commands, one password", tg.execed == ["hostname", "ver"], str(tg.execed))

    print("\nadmin exec session")
    tg = make({"exec_admin_password": "rootpw"})
    orig_elevated = notify_channels.TelegramChannel._is_elevated
    notify_channels.TelegramChannel._is_elevated = staticmethod(lambda: True)
    try:
        check("/run admin prompts", incoming(tg, "/run admin") is True)
        sess = tg._exec_sessions["42"]
        check("admin level recorded", sess["level"] == "admin")
        check("admin password opens it", incoming(tg, "rootpw") is True)
        check("admin session open", tg._exec_sessions["42"]["state"] == "open")
        incoming(tg, "whoami")
        check("admin command ran", tg.execed == ["whoami"])
    finally:
        notify_channels.TelegramChannel._is_elevated = orig_elevated

    tg = make({"exec_admin_password": "rootpw"})
    notify_channels.TelegramChannel._is_elevated = staticmethod(lambda: False)
    check(
        "admin exec refused when not elevated",
        incoming(tg, "/run admin") is True
        and "not" in tg.sent[-1].lower()
        and "elevated" in tg.sent[-1].lower(),
    )
    check("no session was opened", "42" not in tg._exec_sessions)
    notify_channels.TelegramChannel._is_elevated = orig_elevated

    tg = make()
    check(
        "/run admin disabled without a password",
        incoming(tg, "/run admin") is True and "disabled" in tg.sent[-1].lower(),
    )

    print("\naccess control")
    tg = make()
    check("viewer cannot open a session", incoming(tg, "/run", admin=False) is True)
    check("viewer got the owner-only reply", "owner" in tg.sent[-1].lower())
    check("no session for the viewer", not tg._exec_sessions)
    check(
        "bad /run args rejected",
        incoming(tg, "/run bogus") is True and "Usage" in tg.sent[-1],
    )

    print("\nbutton-driven session (menu tile)")
    tg = make()
    tg._exec_callback("exec:toggle", chat_id=1, sender_id=42, admin=True)
    check("toggle opens the password prompt", any("password" in s.lower() for s in tg.sent))
    check("prompt offers a cancel button path", "42" in tg._exec_sessions)
    tg._exec_callback("exec:cancel", chat_id=1, sender_id=42, admin=True)
    check("cancel button closes the await session", "42" not in tg._exec_sessions)

    tg._exec_callback("exec:toggle", chat_id=1, sender_id=42, admin=True)
    incoming(tg, "pw123")
    check("session open via button", tg._exec_sessions["42"]["state"] == "open")
    incoming(tg, "hostname")
    tg._exec_callback("exec:lock", chat_id=1, sender_id=42, admin=True)
    check("lock button wipes the session", "42" not in tg._exec_sessions)
    check("lock button deleted the outputs", len(tg.deleted) >= 3, str(tg.deleted))

    tg = make()
    tg._exec_callback("exec:lock", chat_id=1, sender_id=42, admin=True)
    check("lock with no session says so", "No exec session" in tg.sent[-1])
    tg._exec_callback("exec:toggle", chat_id=1, sender_id=42, admin=False)
    check("viewer cannot open via button", "owner" in tg.sent[-1].lower())

    print("\n/run lock without a session")
    tg = make()
    check("lock is consumed", incoming(tg, "/run lock") is True)
    check("told there is nothing open", "No exec session" in tg.sent[-1])

    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all exec-session tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
