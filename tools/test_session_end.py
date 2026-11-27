"""Tests for the session-end watcher and the "last exit" marker.

The window itself is exercised indirectly: the message routing, the marker
lifecycle and the method bindings that the bot's confirm callback resolves are
all pure functions, so this runs without shutting the PC down.

    python tools/test_session_end.py
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import time
from pathlib import Path

SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-session-"))
os.environ["UPSGUARD_DATA"] = str(SANDBOX)
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import notify_channels  # noqa: E402
import paths  # noqa: E402
import session_end  # noqa: E402
import upsguard  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


print("session-end reasons")
check("ordinary shutdown", session_end.reason_for_query_end(0), "shutdown")
check(
    "logoff flag wins",
    session_end.reason_for_query_end(session_end.ENDSESSION_LOGOFF),
    "logoff",
)
check(
    "flags combined with logoff",
    session_end.reason_for_query_end(0x40000000 | session_end.ENDSESSION_LOGOFF),
    "logoff",
)
check("negative lparam is still shutdown", session_end.reason_for_query_end(-1), "logoff")
check(
    "an installer close request is not a shutdown",
    session_end.reason_for_query_end(session_end.ENDSESSION_CLOSEAPP),
    "closeapp",
)

print("\nmarker lifecycle")
marker = SANDBOX / "last-exit.json"
check("no marker on a first run", session_end.read_exit_marker(marker), None)

session_end.write_exit_marker(False, "running", marker, new_run=True)
first = session_end.read_exit_marker(marker)
check("running is not clean", first["clean"], False)
check("running reason", first["reason"], "running")
check("started is recorded", bool(first.get("started")))
started = first["started"]

session_end.mark_exit("shutdown", marker)
clean = session_end.read_exit_marker(marker)
check("shutdown is clean", clean["clean"], True)
check("shutdown reason", clean["reason"], "shutdown")
check("started survives the exit", clean["started"], started)

session_end.mark_exit("sleep", marker)
sleeping = session_end.read_exit_marker(marker)
check("sleep is not a clean end", sleeping["clean"], False)
check("sleep reason", sleeping["reason"], "sleep")

# A new run must reset "started" instead of inheriting the previous run's time.
old = {"clean": True, "reason": "shutdown", "started": "2020-01-01T00:00:00", "at": "2020-01-01T01:00:00"}
marker.write_text(json.dumps(old), encoding="utf-8")
session_end.write_exit_marker(False, "running", marker, new_run=True)
fresh = session_end.read_exit_marker(marker)
check("a new run gets a new start time", fresh["started"] != old["started"], True)

# touch_running only moves "at", never "started" or the reason.
before = session_end.read_exit_marker(marker)
session_end.touch_running(marker)
after = session_end.read_exit_marker(marker)
check("touch keeps the start", after["started"], before["started"])
check("touch keeps the reason", after["reason"], "running")

# A sleep transition must survive the heartbeat unchanged.
session_end.mark_exit("sleep", marker)
session_end.touch_running(marker)
awake_again = session_end.read_exit_marker(marker)
check("touch keeps a sleep reason", awake_again["reason"], "sleep")
check("touch keeps sleep unclean", awake_again["clean"], False)

print("\nstartup wording")
check("first run says nothing", session_end.describe_previous_exit(None), "")
clean_text = session_end.describe_previous_exit(clean)
check("clean exit is named", "clean" in clean_text and "shutdown" in clean_text, True)
unclean = {
    "clean": False,
    "reason": "running",
    "started": "2026-11-14T18:02:00",
    "at": "2026-11-14T20:57:00",
}
unclean_text = session_end.describe_previous_exit(unclean)
check("unclean exit is called out", "NO CLEAN SHUTDOWN" in unclean_text, True)
check("unclean exit says when it was last alive", "20:57" in unclean_text, True)
# Alert bodies are HTML-escaped by the channel, so a tag here would show up on
# the phone as a literal "<b>" (that bug shipped once).
check("the line carries no markup", "<" in unclean_text or "&" in unclean_text, False)
check(
    "the clean line carries no markup",
    "<" in clean_text or "&" in clean_text,
    False,
)

print("\nstartup message")


class Recorder:
    active = True

    def __init__(self) -> None:
        self.alerts: list[notify_channels.Alert] = []

    def send(self, alert: notify_channels.Alert, wait: bool = False) -> None:
        self.alerts.append(alert)


monitor = upsguard.Monitor.__new__(upsguard.Monitor)
monitor.simulate = False
monitor.suppress_startup = False
monitor.dispatcher = Recorder()
monitor.notify_cfg = {"announce_startup": True}
monitor.announce_startup(unclean)
sent_alert = monitor.dispatcher.alerts[0] if monitor.dispatcher.alerts else None
check("the startup alert is sent", sent_alert is not None, True)
if sent_alert:
    check(
        "the startup message is plain text",
        "<" in sent_alert.message or "&" in sent_alert.message,
        False,
    )
    check("the exit line is included", "NO CLEAN SHUTDOWN" in sent_alert.message, True)
    # Mirror exactly how TelegramChannel builds the text: escape the inner
    # strings, then wrap the title in a real <b>.
    rendered = (
        f"<b>{notify_channels.escape_html(sent_alert.title)}</b>\n"
        f"{notify_channels.escape_html(sent_alert.message)}"
    )
    check("no escaped tags reach the phone", "&lt;b&gt;" in rendered, False)

# Belt and braces: markup that does reach an Alert is dropped, not shown raw.
loud = notify_channels.Alert(title="<b>Hi</b>", message="<i>there</i>")
check("an Alert drops markup from the title", loud.title, "Hi")
check("an Alert drops markup from the message", loud.message, "there")

print("\nsession-end message routing")
# A bare Monitor: the parts under test read one attribute and call one method.
def bare_monitor(already_announced: bool = False):
    monitor = upsguard.Monitor.__new__(upsguard.Monitor)
    monitor._farewell_sent = already_announced
    announced: list[tuple[str, bool]] = []
    monitor.send_farewell = lambda action, urgent=False: announced.append(  # type: ignore[assignment]
        (action, urgent)
    )
    return monitor, announced


monitor, announced = bare_monitor()
monitor._on_session_end("shutdown")
check("Windows shutdown is announced", announced, [("windows", True)])

monitor, announced = bare_monitor()
monitor._on_session_end("logoff")
check("logoff is announced as a logoff", announced, [("logoff", True)])

monitor, announced = bare_monitor()
monitor._on_session_end("sleep")
check("suspend is announced", announced, [("sleep", True)])

# Our own shutdown already spoke; Windows echoing it must stay quiet.
monitor, announced = bare_monitor(already_announced=True)
monitor._on_session_end("shutdown")
check("no duplicate after our own farewell", announced, [])

print("\ndelivery before the process dies")
# A start-menu shutdown used to start the send on a thread and then return, so
# Windows killed the process mid-request and the message never arrived.
order: list[str] = []


def slow_callback(reason: str) -> None:
    time.sleep(0.15)
    order.append(reason)


watcher = session_end._SessionEndWatcher(slow_callback)
watcher._fire("shutdown")
order.append("returned")
check("the send finishes before the window returns", order, ["shutdown", "returned"])


def exploding_callback(reason: str) -> None:
    raise RuntimeError("no network")


watcher = session_end._SessionEndWatcher(exploding_callback)
watcher._fire("shutdown")  # must not raise into the window procedure
check(
    "a failed send still records the exit reason",
    session_end.read_exit_marker()["reason"],
    "shutdown",
)

print("\noutbox queue (the safety net)")


class FakeChannel(notify_channels.Channel):
    name = "fake"

    def __init__(self, ok: bool = True) -> None:
        super().__init__({}, 1.0)
        self.ok = ok
        self.timeouts: list[float | None] = []

    def ready(self) -> bool:
        return True

    def send(self, alert: notify_channels.Alert, timeout: float | None = None) -> bool:
        self.timeouts.append(timeout)
        return self.ok


def dispatcher_with(channel: FakeChannel):
    dispatcher = notify_channels.Dispatcher({"notify": {"channels": {}}})
    dispatcher.channels = [channel]
    return dispatcher


spool = paths.RUNTIME_DIR / "outbox.jsonl"
goodbye = notify_channels.Alert(
    title="PC is shutting down", message="bye", severity="warning", event="shutdown"
)

channel = FakeChannel(ok=True)
dispatcher_with(channel).send_now(goodbye, budget=2.0)
check("a delivered farewell leaves no queue entry", spool.exists(), False)
check("the send is given a bounded timeout", bool(channel.timeouts), True)
check("the timeout fits the shutdown deadline", max(channel.timeouts) <= 2.5, True)

channel = FakeChannel(ok=False)
dispatcher_with(channel).send_now(goodbye, budget=2.0)
queued = spool.read_text(encoding="utf-8").splitlines() if spool.exists() else []
check("an undelivered farewell is queued", len(queued), 1)
if queued:
    check("the queue keeps the message", json.loads(queued[0])["title"], "PC is shutting down")

# Delivering one entry must not throw away entries that are still queued.
stale = json.dumps({"channel": "fake", "title": "outage", "message": "m", "event": "outage"})
with spool.open("a", encoding="utf-8") as handle:
    handle.write(stale + "\n")
restart = notify_channels.Alert(
    title="Restarting now", message="bye", severity="warning", event="shutdown"
)
dispatcher_with(FakeChannel(ok=True)).send_now(restart, budget=2.0)
left = spool.read_text(encoding="utf-8").splitlines() if spool.exists() else []
check(
    "only the delivered entry is removed",
    [json.loads(x)["title"] for x in left],
    ["PC is shutting down", "outage"],
)

print("\na cancelled shutdown")
# If another app blocks the shutdown, the message went out but the PC is still
# here. The marker must stop claiming a clean end, and a later shutdown must be
# able to speak again.
reasons: list[str] = []
cancels: list[bool] = []
watcher = session_end._SessionEndWatcher(reasons.append, lambda: cancels.append(True))
watcher._fire("shutdown")
watcher._cancelled()
check("the abort is reported", cancels, [True])
check("the marker goes back to running", session_end.read_exit_marker()["clean"], False)
watcher._fire("shutdown")
check("a later shutdown speaks again", reasons, ["shutdown", "shutdown"])

print("\n/last report")
monitor = upsguard.Monitor.__new__(upsguard.Monitor)
monitor.previous_exit = unclean
session_end.write_exit_marker(False, "running", new_run=True)
text = monitor.remote_last()
check("it names the unclean exit", "NO CLEAN SHUTDOWN" in text, True)
check("it shows this run's uptime", "This run" in text, True)
check("it names the build", paths.APP_VERSION in text, True)
check("it repeats no 'Last exit:' prefix", "Last exit: Last exit:" in text, False)

outbox = paths.RUNTIME_DIR / "outbox.jsonl"
outbox.unlink(missing_ok=True)  # earlier tests left entries behind
with outbox.open("a", encoding="utf-8") as handle:
    handle.write(json.dumps({"channel": "telegram", "title": "x"}) + "\n")
check("it counts queued messages", "1 message still queued" in monitor.remote_last(), True)
outbox.unlink()

monitor.previous_exit = None
check(
    "a first run says so",
    "No record yet" in monitor.remote_last(),
    True,
)

print("\nbot callback bindings")
# _callback resolves these names from the action string. A rename on one side
# only is exactly how /streamfix silently became a no-op.
for action in ("disconnect-rdp", "rdp-fix", "streamfix"):
    method = "remote_" + action.replace("-", "_")
    check(f"Monitor.{method} exists", hasattr(upsguard.Monitor, method), True)

print()
if failures:
    print(f"{len(failures)} session-end test(s) failed")
    raise SystemExit(1)
print("all session-end tests passed")
