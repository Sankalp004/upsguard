"""Behaviour tests for the remote command router (no network, no real shutdown).

    python tools/test_remote_commands.py
"""

from __future__ import annotations

import logging
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths  # noqa: E402
import permissions  # noqa: E402
import remote_commands  # noqa: E402

logging.disable(logging.CRITICAL)  # keep the test output readable

failures: list[str] = []


def check(label: str, ok: bool, detail: str = "") -> None:
    if ok:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}{' - ' + detail if detail else ''}")
        failures.append(label)


class FakeMonitor:
    state = "online"
    paused = False
    deadline = None
    last_probe = None
    delay = 600
    dry_run = False
    timer_enabled = True
    dnd: dict = {}
    readonly = False

    def __init__(self) -> None:
        self.calls: list[tuple] = []
        self.user_rights: dict[int, set[str]] = {
            864105847: set(permissions.ALL),
            222: set(permissions.DEFAULT),
        }
        self.user_names: dict[int, str] = {
            864105847: "Owner (@owner)",
            222: "Guest Person",
        }

    def set_timer(self, enabled: bool) -> None:
        self.timer_enabled = enabled
        self.calls.append(("timer", enabled))

    def set_delay(self, seconds: int) -> None:
        self.delay = seconds
        self.calls.append(("delay", seconds))

    def plug_entries(self) -> list[tuple[int, str, str, str]]:
        return [
            (1, "192.168.1.2", "P110", "60:15:6f:28:36:3f"),
            (2, "192.168.1.3", "P116M", "d4:d6:df:bf:45:6b"),
        ]

    def rename_plug(self, selector: str, name: str) -> tuple[bool, str]:
        self.calls.append(("name", selector, name))
        return True, f"Done - {selector} is now called {name}."

    def telegram_users(self) -> list[tuple[int, str, tuple[str, ...], bool]]:
        return [
            (
                user_id,
                self.user_names.get(user_id, ""),
                tuple(name for name in permissions.ORDER if name in rights),
                user_id in self.telegram_owner_ids(),
            )
            for user_id, rights in sorted(self.user_rights.items())
        ]

    def telegram_owner_ids(self) -> set[int]:
        return {864105847}

    def set_telegram_user(self, user_id, perms) -> None:
        user_id = int(user_id)
        self.user_rights[user_id] = set(perms)
        self.calls.append(("set_user", user_id, tuple(perms)))

    def remove_telegram_user(self, user_id) -> bool:
        user_id = int(user_id)
        existed = user_id in self.user_rights
        self.user_rights.pop(user_id, None)
        self.user_names.pop(user_id, None)
        self.calls.append(("remove_user", user_id))
        return existed

    def remember_user_name(self, user_id, name: str) -> None:
        self.calls.append(("remember", user_id, name))

    def dnd_text(self) -> str:
        return "Quiet hours off\nAlarm is on"

    def mute_alarm(self, minutes, mode: str = "silent") -> str:
        self.calls.append(("mute", minutes, mode))
        return "Done - the PC alarm is muted."

    def unmute_alarm(self) -> str:
        self.calls.append(("unmute",))
        return "Done - the PC alarm is back on."

    def set_dnd_schedule(self, enabled: bool) -> str:
        self.calls.append(("dnd_schedule", enabled))
        return f"Done - quiet hours {'on' if enabled else 'off'}."

    def set_dnd_window(self, start: str, end: str) -> str:
        self.calls.append(("dnd_window", start, end))
        return f"Done - quiet hours {start}-{end}."

    def set_dnd_mode(self, mode: str) -> str:
        self.calls.append(("dnd_mode", mode))
        return f"Done - DND mode {mode}."

    def set_dnd_keep(self, keep: bool) -> str:
        self.calls.append(("dnd_keep", keep))
        return f"Done - keep critical {keep}."

    def remote_power(self, action: str, seconds: int) -> str:
        self.calls.append(("power", action, seconds))
        return f"power:{action}:{seconds}"

    def remote_cancel(self) -> str:
        self.calls.append(("cancel",))
        return "cancelled"

    def remote_sessions(self) -> str:
        self.calls.append(("sessions",))
        return "sessions:text"

    def remote_disconnect_rdp(self) -> str:
        self.calls.append(("rdp_disconnect",))
        return "rdp done"

    def remote_streamfix(self) -> str:
        self.calls.append(("streamfix",))
        return "fix done"

    def remote_rdp_fix(self) -> str:
        self.calls.append(("rdp_fix",))
        return "rdp fix done"

    def pause(self) -> None:
        self.paused = True
        self.calls.append(("pause",))

    def resume(self) -> None:
        self.paused = False
        self.calls.append(("resume",))

    def show_test_alert(self, seconds: int) -> None:
        self.calls.append(("alert", seconds))

    def set_readonly(self, enabled: bool) -> None:
        self.readonly = enabled
        self.calls.append(("readonly", enabled))

    def remote_exec(self, command: str) -> str:
        self.calls.append(("exec", command))
        return "exec:ok"

    def remote_last(self) -> str:
        self.calls.append(("last",))
        return "<b>Last exit</b>\nNO CLEAN SHUTDOWN - power loss or crash."


def token_from(reply) -> str:
    data = reply.buttons[0][0][1]
    return data.split(":")[-1]


def main() -> int:
    print("/help and /status")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    check("/help lists commands", "/shutdown" in rc.handle("/help").text)
    check("/status reports armed", "armed" in rc.handle("/status").text)
    check("/status mentions the grace", "10 min" in rc.handle("/status").text)
    check(
        "/status carries the build number",
        f"v{paths.APP_VERSION}" in rc.handle("/status").text,
    )
    check("/last answers", "NO CLEAN SHUTDOWN" in rc.handle("/last").text)
    check("menu offers /last", any("menu:last" in str(button) for row in rc.handle("/menu").buttons for button in row))
    check("unknown command", "Unknown command" in rc.handle("/nope").text)
    check(
        "bot suffix tolerated",
        "Unknown command" not in rc.handle("/status@Tracker007bot").text,
    )

    print("\n/shutdown is two-step")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    offer = rc.handle("/shutdown 5")
    check("offers instead of acting", monitor.calls == [], str(monitor.calls))
    check("has confirm buttons", bool(offer.buttons))
    check("default label", "shut down" in offer.text.lower())

    token = token_from(offer)
    answer = rc.handle(f"cmd:yes:{token}")
    check("confirm runs the action", monitor.calls == [("power", "shutdown", 300)], str(monitor.calls))
    check("confirm replies", "power:shutdown:300" in answer.text)
    replay = rc.handle(f"cmd:yes:{token}")
    check("token is single use", "expired" in replay.text.lower())
    check("replay did not act", len(monitor.calls) == 1)

    print("\ndecline and expiry")
    offer = rc.handle("/restart")
    rc.handle(f"cmd:no:{token_from(offer)}")
    check("decline does nothing", len(monitor.calls) == 1)

    offer = rc.handle("/shutdown")
    token = token_from(offer)
    action, seconds, _, _ = rc._pending[token]
    rc._pending[token] = (action, seconds, time.time() - 1, None)
    check("expired token rejected", "expired" in rc.handle(f"cmd:yes:{token}").text.lower())
    check("expired token did not act", len(monitor.calls) == 1)

    print("\nargument handling")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    rc.handle(f"cmd:yes:{token_from(rc.handle('/shutdown 0'))}")
    check("floor is 10 s", monitor.calls == [("power", "shutdown", 10)], str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/restart 15'))}")
    check("minutes parsed", monitor.calls[-1] == ("power", "restart", 900), str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/shutdown abc'))}")
    check("garbage falls back to default", monitor.calls[-1] == ("power", "shutdown", 300), str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/shutdown 90s'))}")
    check("seconds suffix", monitor.calls[-1] == ("power", "shutdown", 90), str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/shutdown 5m'))}")
    check("minutes suffix", monitor.calls[-1] == ("power", "shutdown", 300), str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/shutdown 2h'))}")
    check("hours suffix", monitor.calls[-1] == ("power", "shutdown", 7200), str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/shutdown 1'))}")
    check("bare number means minutes", monitor.calls[-1] == ("power", "shutdown", 60), str(monitor.calls))

    print("\nmisc commands")
    rc.handle(f"cmd:yes:{token_from(rc.handle('/sleep'))}")
    check("sleep passes 0 seconds", monitor.calls[-1] == ("power", "sleep", 0), str(monitor.calls))
    rc.handle(f"cmd:yes:{token_from(rc.handle('/hibernate'))}")
    check("hibernate passes 0 seconds", monitor.calls[-1] == ("power", "hibernate", 0), str(monitor.calls))

    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    rc.handle("/pause")
    check("/pause calls monitor", monitor.paused is True)
    rc.handle("/resume")
    check("/resume calls monitor", monitor.paused is False)
    rc.handle("/alert 5")
    check("/alert passes seconds", monitor.calls[-1] == ("alert", 5))
    rc.handle("/alert 9999")
    check("/alert is capped", monitor.calls[-1] == ("alert", remote_commands.MAX_ALERT_SECONDS))
    rc.handle("/cancel")
    check("/cancel aborts", monitor.calls[-1] == ("cancel",))

    print("\noutage countdown wins")
    monitor = FakeMonitor()
    monitor.state = "countdown"
    monitor.deadline = time.time() + 120
    rc = remote_commands.RemoteCommands(monitor)
    reply = rc.handle("/shutdown")
    check("refuses during an outage", "already running" in reply.text)
    check("refusal has no buttons", reply.buttons is None)
    check("no action offered", monitor.calls == [])

    print("\nmenu, timer and delay")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)

    menu = rc.handle("/menu")
    check("menu has buttons", bool(menu.buttons))
    flat = [data for row in menu.buttons for _, data in row]
    check("menu offers the timer", "menu:timer" in flat)
    check("menu offers shutdown", "menu:shutdown" in flat)

    reply = rc.handle("/timer off")
    check("timer turned off", monitor.timer_enabled is False)
    check("reply says OFF", "OFF" in reply.text)
    check("no power action from the toggle", monitor.calls == [("timer", False)], str(monitor.calls))

    rc.handle("menu:timer")
    check("menu button toggles it back on", monitor.timer_enabled is True)

    picker = rc.handle("menu:delay")
    check("delay picker has choices", bool(picker.buttons))
    rc.handle("delay:900")
    check("delay button sets 15 min", monitor.delay == 900, str(monitor.delay))
    rc.handle("/delay 20m")
    check("/delay parses 20m", monitor.delay == 1200, str(monitor.delay))
    check("/status mentions the timer", "timer" in rc.handle("/status").text.lower())

    print("\nview-only users")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    viewer = dict(sender_id=222, admin=False, owner=False, perms=frozenset({"view"}))
    check("viewer sees status", "Monitoring" in rc.handle("/status", **viewer).text)
    denied = rc.handle("/shutdown", **viewer)
    check("viewer cannot shut down", "do not have" in denied.text)
    check("denial names the right", "power" in denied.text)
    check("nothing acted", monitor.calls == [], str(monitor.calls))
    flat = [data for row in rc.handle("/menu", **viewer).buttons for _, data in row]
    check("viewer menu hides power buttons", "menu:shutdown" not in flat)
    check("viewer menu keeps status", "menu:status" in flat)
    check(
        "viewer cannot toggle the timer",
        "do not have" in rc.handle("menu:timer", **viewer).text,
    )
    check("timer unchanged", monitor.timer_enabled is True)
    check(
        "viewer cannot confirm an unknown token",
        "expired" in rc.handle("cmd:yes:abc", **viewer).text.lower(),
    )

    print("\nper-right gating")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    power_only = dict(
        sender_id=222, admin=False, owner=False, perms=frozenset({"view", "power"})
    )
    offer = rc.handle("/shutdown 5", **power_only)
    check("power right may shut down", bool(offer.buttons))
    rc.handle(f"cmd:no:{token_from(offer)}", **power_only)
    check(
        "power right does not grant the timer",
        "do not have" in rc.handle("/timer off", **power_only).text,
    )
    check(
        "power right does not grant renaming",
        "do not have" in rc.handle("/name 1 Desk", **power_only).text,
    )
    check(
        "power right does not grant sessions",
        "do not have" in rc.handle("/sessions", **power_only).text,
    )
    alarm = dict(
        sender_id=222, admin=False, owner=False, perms=frozenset({"view", "alarm"})
    )
    check("alarm right may mute", "Done" in rc.handle("/dnd 1h", **alarm).text)
    check(
        "alarm right may not show the alert",
        "do not have" in rc.handle("/alert 5", **alarm).text,
    )

    print("\nconfirmations are bound to the sender and their rights")
    owner = dict(sender_id=864105847, admin=True, owner=True)
    offer = rc.handle("/shutdown 5", **owner)
    token = token_from(offer)
    check(
        "someone else cannot confirm",
        "someone else" in rc.handle(f"cmd:yes:{token}", **power_only).text,
    )
    check(
        "the owner can still confirm",
        rc.handle(f"cmd:yes:{token}", **owner).text.startswith("Done."),
    )
    offer = rc.handle("/shutdown 5", **owner)
    token = token_from(offer)
    revoked = dict(
        sender_id=864105847, admin=False, owner=False, perms=frozenset({"view"})
    )
    check(
        "a revoked sender cannot confirm",
        "do not have" in rc.handle(f"cmd:yes:{token}", **revoked).text,
    )
    rc.handle(f"cmd:no:{token}", **owner)  # tidy the pending entry

    print("\nevery command answers with a confirmation")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    for command in (
        "/status",
        "/menu",
        "/help",
        "/alert 5",
        "/timer on",
        "/delay 5m",
        "/pause",
        "/resume",
        "/cancel",
    ):
        check(f"{command} replies", bool(rc.handle(command).text.strip()))
    for command in ("/timer on", "/pause", "/resume", "/alert 5", "/delay 5m"):
        check(f"{command} says Done", "Done" in rc.handle(command).text)

    offer = rc.handle("/shutdown 5m")
    check("offer has buttons", bool(offer.buttons))
    done = rc.handle(f"cmd:yes:{token_from(offer)}")
    check("confirmed action says Done", done.text.startswith("Done."))
    check("confirmed action reports the result", "power:shutdown" in done.text)

    print("\nnames, users and alarm DND")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    plugs = rc.handle("/plugs")
    check("plugs lists the names", "P110" in plugs.text and "P116M" in plugs.text)
    check("plugs lists the addresses", "192.168.1.2" in plugs.text)
    renamed = rc.handle("/name 1 Desk plug")
    check("name confirms", "Done" in renamed.text)
    check("name reached the monitor", ("name", "1", "Desk plug") in monitor.calls, True)
    users = rc.handle("/users")
    check("users shows a name", "Owner (@owner)" in users.text)
    check("users shows the id", "864105847" in users.text)
    check("users shows rights", "view" in users.text)
    check("users shows owner all-rights", "every right" in users.text)

    print("\n/users management (owner only)")
    added = rc.handle("/users add 333")
    check("add confirms", "Added" in added.text)
    check(
        "add starts view-only",
        monitor.user_rights.get(333) == set(permissions.DEFAULT),
        str(monitor.user_rights.get(333)),
    )
    check(
        "add says it is immediate",
        "immediately" in added.text,
    )
    rc.handle("/users add 444 operator")
    check(
        "add accepts a preset",
        monitor.user_rights.get(444) == set(permissions.PRESETS["operator"]),
        str(monitor.user_rights.get(444)),
    )
    rc.handle("/users remove 444")
    check(
        "adding twice is refused",
        "already" in rc.handle("/users add 333").text,
    )
    rc.handle("/users allow 333 power,alarm")
    check(
        "allow adds rights",
        {"view", "power", "alarm"} <= monitor.user_rights.get(333, set()),
        str(monitor.user_rights.get(333)),
    )
    rc.handle("/users deny 333 power")
    check(
        "deny removes only that right",
        "power" not in monitor.user_rights.get(333, set())
        and "alarm" in monitor.user_rights.get(333, set()),
        str(monitor.user_rights.get(333)),
    )
    rc.handle("/users set 333 view,sessions")
    check(
        "set replaces the whole set",
        monitor.user_rights.get(333) == {"view", "sessions"},
        str(monitor.user_rights.get(333)),
    )
    check(
        "unknown right rejected",
        "Unknown right" in rc.handle("/users add 444 nonsense").text,
    )
    check(
        "non-numeric id rejected",
        "number" in rc.handle("/users add @someone").text,
    )
    check(
        "owner cannot be changed",
        "owner account" in rc.handle("/users remove 864105847").text,
    )
    check(
        "/users rights lists the catalog",
        "power" in rc.handle("/users rights").text
        and "shell" in rc.handle("/users rights").text.lower(),
    )
    removed = rc.handle("/users remove 333")
    check("remove confirms", "Removed" in removed.text)
    check("remove drops the person", 333 not in monitor.user_rights)
    dnd = rc.handle("/dnd 1h")
    check("dnd confirms", "Done" in dnd.text)
    check("dnd muted for an hour", ("mute", 60, "silent") in monitor.calls, True)
    check("dnd off unmutes", "Done" in rc.handle("/dnd off").text)
    check("dnd schedule parses a window", "22:00" in rc.handle("/dnd schedule 22:00-07:00").text)
    check(
        "dnd schedule reached the monitor",
        ("dnd_window", "22:00", "07:00") in monitor.calls,
        True,
    )
    rc.handle("/status", sender_id=864105847, admin=True, sender_name="Owner (@owner)")
    check(
        "sender names are remembered",
        ("remember", 864105847, "Owner (@owner)") in monitor.calls,
        True,
    )

    print("\nviewer limits for the new commands")
    viewer = remote_commands.RemoteCommands(FakeMonitor())
    check("viewer can list plugs", "P110" in viewer.handle("/plugs", admin=False).text)
    check(
        "viewer cannot rename",
        "do not have" in viewer.handle("/name 1 Desk", admin=False).text,
    )
    check(
        "viewer cannot see the user list",
        "Only the owner" in viewer.handle("/users", admin=False).text,
    )
    check(
        "viewer cannot change DND",
        "do not have" in viewer.handle("/dnd 1h", admin=False).text,
    )

    print("\nsession repair commands")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    check("/sessions replies", rc.handle("/sessions").text == "sessions:text")
    check("/sessions reached the monitor", monitor.calls[-1] == ("sessions",))
    offer = rc.handle("/rdp disconnect")
    check("/rdp disconnect offers first", ("rdp_disconnect",) not in monitor.calls)
    check("rdp offer has buttons", bool(offer.buttons))
    check("rdp label", "disconnect" in offer.text.lower())
    done = rc.handle(f"cmd:yes:{token_from(offer)}")
    check("rdp confirm runs the action", monitor.calls[-1] == ("rdp_disconnect",), str(monitor.calls))
    check("rdp confirm replies", "rdp done" in done.text)
    offer = rc.handle("/streamfix")
    done = rc.handle(f"cmd:yes:{token_from(offer)}")
    check("streamfix confirm runs", monitor.calls[-1] == ("streamfix",), str(monitor.calls))
    check("streamfix replies", "fix done" in done.text)
    declined = rc.handle("/rdp disconnect")
    rc.handle(f"cmd:no:{token_from(declined)}")
    check("rdp decline does nothing", monitor.calls[-1] == ("streamfix",), str(monitor.calls))
    check("/rdp alone lists sessions", "sessions:text" in rc.handle("/rdp").text)
    offer = rc.handle("/rdp fix")
    check("/rdp fix offers first", ("rdp_fix",) not in monitor.calls)
    check("rdp fix label", "repair" in offer.text.lower() or "disconnect" in offer.text.lower())
    done = rc.handle(f"cmd:yes:{token_from(offer)}")
    check("rdp fix confirm runs", monitor.calls[-1] == ("rdp_fix",), str(monitor.calls))
    check("rdp fix replies", "rdp fix done" in done.text)
    before = len(monitor.calls)
    offer = rc.handle("/rdpfix")
    check("/rdpfix alias offers", bool(offer.buttons) and ("rdp_fix",) not in monitor.calls[before:])
    rc.handle(f"cmd:yes:{token_from(offer)}")
    check("/rdpfix confirm runs", monitor.calls[-1] == ("rdp_fix",), str(monitor.calls))
    menu = rc.handle("/menu")
    flat = [data for row in menu.buttons for _, data in row]
    check("menu offers the bundled fix", "menu:rdpfix" in flat)

    print("\nviewer limits for session commands")
    viewer = remote_commands.RemoteCommands(FakeMonitor())
    check(
        "viewer cannot list sessions",
        "do not have" in viewer.handle("/sessions", admin=False).text,
    )
    check(
        "viewer cannot disconnect rdp",
        "do not have" in viewer.handle("/rdp disconnect", admin=False).text,
    )
    check(
        "viewer cannot streamfix",
        "do not have" in viewer.handle("/streamfix", admin=False).text,
    )

    print("\nexec read-only mode (menu commands unaffected)")
    import actions

    monitor = FakeMonitor()
    monitor.readonly = True
    rc = remote_commands.RemoteCommands(monitor)
    check("readonly status still answers", "Monitoring" in rc.handle("/status").text)
    offer = rc.handle("/shutdown 5")
    check("menu commands still work in readonly", bool(offer.buttons))
    check("readonly confirm still works", "expired" in rc.handle("cmd:yes:abc").text.lower())
    check("readonly status command", "ON" in rc.handle("/readonly").text)
    off = rc.handle("/readonly off")
    check("readonly can be turned off", monitor.readonly is False)
    check("readonly off confirms", "OFF" in off.text)

    print("\nexec read-only command filter")
    for good in (
        "ipconfig", "ping 8.8.8.8", "tasklist", "netstat -ano",
        "systeminfo", "qwinsta", "whoami", "ipconfig | findstr IPv4",
    ):
        check(f"read-only allows {good!r}", actions.is_readonly_command(good))
    for bad in (
        "shutdown /s", "taskkill /pid 1 /f", "net user hacker pass /add",
        "ipconfig > C:\\out.txt", "ipconfig & shutdown /s",
        "powershell -c Get-Process", "del C:\\x", "echo hi > f.txt",
        "", "   ",
    ):
        check(f"read-only blocks {bad!r}", not actions.is_readonly_command(bad))

    print("\nviewers cannot toggle read-only")
    viewer = remote_commands.RemoteCommands(FakeMonitor())
    check(
        "viewer cannot toggle readonly",
        "do not have" in viewer.handle("/readonly on", admin=False).text,
    )

    print("\nmenu dashboard shows live state")
    monitor = FakeMonitor()
    monitor.readonly = True
    rc = remote_commands.RemoteCommands(monitor)
    rc.exec_status = lambda: "admin"
    menu = rc.handle("/menu")
    labels = [label for row in menu.buttons for label, _ in row]
    flat = [data for row in menu.buttons for _, data in row]
    check("dashboard shows exec RO ON", any("Exec RO: ON" in l for l in labels), str(labels))
    check("dashboard shows exec ADMIN", any("Exec: ADMIN" in l for l in labels), str(labels))
    check("dashboard shows outage clear", any(l == "Outage: clear" for l in labels), str(labels))
    check("dashboard shows timer", any(l.startswith("Timer:") for l in labels))
    check("dashboard shows plugs state", any(l.startswith("Plugs:") for l in labels))
    check("dashboard has disconnect rdp tile", "menu:rdpdisc" in flat)
    check("menu text mentions exec", "Exec session" in menu.text)
    check("menu:exec explains the flow", "/run" in rc.handle("menu:exec").text)
    rc.handle("menu:readonlyoff")
    check("menu:readonlyoff turns it off", monitor.readonly is False)
    monitor.state = "countdown"
    monitor.deadline = time.time() + 95
    menu = rc.handle("/menu")
    labels = [label for row in menu.buttons for label, _ in row]
    check("dashboard counts the outage down", any(l.startswith("Outage: 1:") for l in labels), str(labels))

    print("\nstatus during a countdown")
    monitor = FakeMonitor()
    monitor.state = "countdown"
    monitor.deadline = time.time() + 120
    rc = remote_commands.RemoteCommands(monitor)
    reply = rc.handle("/status")
    check("shows the countdown", "POWER OUTAGE" in reply.text or "shutting down" in reply.text.lower())

    print("\nmalformed callback")
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    check("bad callback rejected", "no longer valid" in rc.handle("cmd:maybe:abc").text)
    check("short callback rejected", "no longer valid" in rc.handle("cmd:yes").text)
    check("nothing acted", monitor.calls == [])

    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all remote-command tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
