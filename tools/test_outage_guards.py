"""Tests for the two outage guards in the state machine.

* ``lan_down_grace_seconds`` - a whole-LAN outage (router reboot) must persist
  before the countdown starts, but a real outage still shuts the PC down.
* ``cancel_snooze_seconds`` - pressing Cancel must not re-arm the alarm 30 s
  later while the plugs are still unreachable.

    python tools/test_outage_guards.py

No network, no sound, no real shutdown: every side channel is stubbed.
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import time
from pathlib import Path

SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-guard-"))
os.environ["UPSGUARD_DATA"] = str(SANDBOX)
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths  # noqa: E402
import probe  # noqa: E402
import upsguard  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


def group(reachable: bool) -> probe.GroupResult:
    return probe.GroupResult(
        results=[
            probe.ProbeResult(host="192.168.1.2", reachable=reachable, note="test"),
            probe.ProbeResult(host="192.168.1.3", reachable=reachable, note="test"),
        ]
    )


LAN_DOWN = {"gateway": "192.168.1.1", "gateway_ok": False, "internet_ok": False}
LAN_UP = {"gateway": "192.168.1.1", "gateway_ok": True, "internet_ok": True}
GATEWAY_ONLY_DOWN = {"gateway": "192.168.1.1", "gateway_ok": False, "internet_ok": True}


def make_monitor(**detection) -> upsguard.Monitor:
    config = json.loads(
        (Path(__file__).resolve().parents[1] / "config.json").read_text(encoding="utf-8")
    )
    config["detection"].update(detection)
    config["notify"]["channels"] = {}
    monitor = upsguard.Monitor(config, dry_run=True)
    monitor.confirm_wait = 0
    monitor.announce = lambda *args, **kwargs: None  # type: ignore[assignment]
    monitor.dispatcher.send = lambda *args, **kwargs: None  # type: ignore[assignment]
    return monitor


def main() -> int:
    paths.ensure_dirs()
    upsguard.actions.cancel_pending_shutdown = lambda: None  # type: ignore[assignment]
    upsguard.desktop_alert.hide = lambda: None  # type: ignore[assignment]

    print("whole-LAN grace")
    monitor = make_monitor(lan_down_grace_seconds=120, network_down_policy="shutdown")
    monitor.network_context = lambda: LAN_DOWN  # type: ignore[assignment]
    down = group(False)

    check("first look does not start the countdown", monitor.confirm_outage(down), False)
    check("the wait is armed", monitor.lan_down_since is not None)
    check("second look inside the wait stays quiet", monitor.confirm_outage(down), False)

    monitor.lan_down_since = time.time() - monitor.lan_grace - 1
    check("a real outage still confirms after the wait", monitor.confirm_outage(down), True)
    check("the wait marker is cleared", monitor.lan_down_since is None)

    print("\nwhole-LAN edge cases")
    monitor = make_monitor(lan_down_grace_seconds=120)
    monitor.network_context = lambda: LAN_DOWN  # type: ignore[assignment]
    monitor.confirm_outage(down)
    monitor.network_context = lambda: LAN_UP  # type: ignore[assignment]
    check("a recovered gateway confirms immediately", monitor.confirm_outage(down), True)
    check("the earlier doubt is cleared", monitor.lan_down_since is None)

    monitor = make_monitor(lan_down_grace_seconds=120)
    monitor.network_context = lambda: GATEWAY_ONLY_DOWN  # type: ignore[assignment]
    check(
        "plugs down, gateway down but internet up confirms immediately",
        monitor.confirm_outage(down),
        True,
    )

    monitor = make_monitor(lan_down_grace_seconds=120, network_down_policy="ignore")
    monitor.network_context = lambda: LAN_DOWN  # type: ignore[assignment]
    check("policy=ignore still suppresses the countdown", monitor.confirm_outage(down), False)
    check("ignore leaves no wait marker", monitor.lan_down_since is None)

    monitor = make_monitor(lan_down_grace_seconds=0)
    monitor.network_context = lambda: LAN_DOWN  # type: ignore[assignment]
    check("grace=0 restores the old instant behaviour", monitor.confirm_outage(down), True)

    print("\ncancel snooze")
    monitor = make_monitor(cancel_snooze_seconds=300)
    monitor.state = upsguard.STATE_COUNTDOWN
    monitor.deadline = time.time() + 600
    monitor.failures = monitor.threshold
    monitor.cancel("cancelled on screen")

    before = time.time()
    check("cancel returns to online", monitor.state, upsguard.STATE_ONLINE)
    check(
        "cancel arms the snooze",
        295 <= monitor.snooze_until - before <= 305,
        True,
    )

    calls = {"count": 0}

    def fake_confirm(result):
        calls["count"] += 1
        return True

    monitor.confirm_outage = fake_confirm  # type: ignore[assignment]
    monitor.start_countdown = lambda: setattr(monitor, "state", upsguard.STATE_COUNTDOWN)  # type: ignore[assignment]

    for _ in range(5):
        monitor.evaluate(group(False))
    check("no re-alarm while snoozed", calls["count"], 0)
    check("still online while snoozed", monitor.state, upsguard.STATE_ONLINE)
    monitor.last_probe = group(False)
    check("status mentions the snooze", "snoozed" in monitor.status_text(), True)

    monitor.snooze_until = time.time() - 1
    monitor.evaluate(group(False))
    monitor.evaluate(group(False))
    monitor.evaluate(group(False))
    check("a real outage alarms once the snooze ends", calls["count"], 1)
    check("the countdown starts", monitor.state, upsguard.STATE_COUNTDOWN)

    monitor.state = upsguard.STATE_ONLINE
    monitor.snooze_until = time.time() + 300
    monitor.evaluate(group(True))
    check("a restore clears the snooze", monitor.snooze_until, 0.0)

    print("\nnon-human cancels")
    monitor = make_monitor(cancel_snooze_seconds=300)
    monitor.cancel("mains power looks restored", snooze=False)
    check("a restore does not snooze", monitor.snooze_until, 0.0)

    monitor.cancel("monitoring disabled")
    check("pausing does not snooze", monitor.snooze_until, 0.0)

    print("\nremote cancel")
    monitor = make_monitor(cancel_snooze_seconds=300)
    monitor.last_probe = group(False)
    reply = monitor.remote_cancel()
    check("remote cancel snoozes a pending outage", monitor.snooze_until > time.time(), True)
    check("the reply explains it", "snoozed" in reply, True)

    print("\npartial coverage")
    monitor = make_monitor(partial_alert_seconds=600)
    monitor.maybe_follow_partial = lambda result: None  # type: ignore[assignment]
    sent: list = []
    monitor.dispatcher.send = lambda alert, wait=False: sent.append(alert)  # type: ignore[assignment]

    def mixed() -> probe.GroupResult:
        return probe.GroupResult(
            results=[
                probe.ProbeResult(host="192.168.1.2", reachable=False, note="test"),
                probe.ProbeResult(host="192.168.1.3", reachable=True, note="test"),
            ]
        )

    monitor.evaluate(mixed())
    check("no warning before the delay", len(sent), 0)
    check("the missing plug is tracked", len(monitor._partial_since), 1)

    key = next(iter(monitor._partial_since))
    monitor._partial_since[key] = time.time() - 601
    monitor.evaluate(mixed())
    check("one warning after the delay", len(sent), 1)
    check("the warning is marked for reduced coverage", sent[0].severity, "warning")

    monitor.evaluate(mixed())
    check("no duplicate warning for the same event", len(sent), 1)

    monitor.evaluate(group(True))
    check("recovery clears the tracker", monitor._partial_since, {})

    monitor.evaluate(mixed())
    key = next(iter(monitor._partial_since))
    monitor._partial_since[key] = time.time() - 601
    monitor.evaluate(mixed())
    check("a new missing-plug event warns again", len(sent), 2)

    monitor = make_monitor(partial_alert_seconds=0)
    monitor.maybe_follow_partial = lambda result: None  # type: ignore[assignment]
    monitor.evaluate(mixed())
    check("partial_alert_seconds=0 disables it", monitor._partial_since, {})

    monitor = make_monitor(partial_alert_seconds=600)
    monitor.maybe_follow_partial = lambda result: None  # type: ignore[assignment]
    monitor.evaluate(mixed())
    monitor._partial_since["10.0.0.9"] = time.time()
    monitor.evaluate(mixed())
    check("a stale address is pruned", "10.0.0.9" in monitor._partial_since, False)

    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all outage-guard tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
