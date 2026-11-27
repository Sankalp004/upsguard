"""Tests for the local-alarm DND logic.

    python tools/test_quiet.py
"""

from __future__ import annotations

import os
import sys
import tempfile
from datetime import datetime
from pathlib import Path

SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-quiet-"))
os.environ["UPSGUARD_DATA"] = str(SANDBOX)
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths  # noqa: E402
import quiet  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


class FakeAlert:
    def __init__(self, severity: str) -> None:
        self.severity = severity


def main() -> int:
    paths.ensure_dirs()
    print("time parsing")
    check("22:00", quiet.parse_hhmm("22:00", -1), 22 * 60)
    check("7:05", quiet.parse_hhmm("7:05", -1), 7 * 60 + 5)
    check("rubbish falls back", quiet.parse_hhmm("later", -1), -1)
    check("formats", quiet.format_hhmm(7 * 60 + 5), "07:05")
    check("days from names", quiet.parse_days("mon,tue"), {0, 1})
    check("every day", quiet.parse_days("all"), set())

    print("\nquiet-hours window")
    dnd = {"enabled": True, "start": "22:00", "end": "07:00", "days": [], "mode": "silent"}
    check("23:00 is quiet", quiet.in_schedule(dnd, datetime(2026, 1, 5, 23, 0)), True)
    check("02:00 is quiet", quiet.in_schedule(dnd, datetime(2026, 1, 6, 2, 0)), True)
    check("06:59 is quiet", quiet.in_schedule(dnd, datetime(2026, 1, 6, 6, 59)), True)
    check("07:00 is awake", quiet.in_schedule(dnd, datetime(2026, 1, 6, 7, 0)), False)
    check("noon is awake", quiet.in_schedule(dnd, datetime(2026, 1, 5, 12, 0)), False)
    check("disabled means awake", quiet.in_schedule({**dnd, "enabled": False}, datetime(2026, 1, 5, 23, 0)), False)

    print("\nweekday filter")
    weeknights = {**dnd, "days": [0, 1, 2, 3, 4]}  # Mon-Fri nights
    check("Monday 23:00 quiet", quiet.in_schedule(weeknights, datetime(2026, 1, 5, 23, 0)), True)
    check(
        "Tuesday 02:00 belongs to Monday night",
        quiet.in_schedule(weeknights, datetime(2026, 1, 6, 2, 0)),
        True,
    )
    check("Saturday 23:00 awake", quiet.in_schedule(weeknights, datetime(2026, 1, 10, 23, 0)), False)
    check(
        "Saturday 02:00 belongs to Friday night",
        quiet.in_schedule(weeknights, datetime(2026, 1, 10, 2, 0)),
        True,
    )

    print("\none-off mute")
    quiet.clear()
    check("nothing muted initially", quiet.muted(), False)
    quiet.mute(60)
    check("a timed mute is active", quiet.muted(), True)
    check("text says silent", "silent" in quiet.mute_text(), True)
    quiet.clear()
    check("cleared", quiet.muted(), False)
    quiet.mute(0)
    check("indefinite mute", quiet.load_mute(), (quiet.MODE_SILENT, 0.0))
    quiet.clear()

    print("\nalarm decision")
    silent = {**dnd, "enabled": False}
    check("normal outside quiet", quiet.action_for(silent, critical=True), quiet.NORMAL)

    quiet.mute(60, quiet.MODE_SILENT)
    check("silent mode mutes a warning", quiet.action_for(silent, critical=False), quiet.MUTE)
    check("silent mode keeps a warning toast", quiet.action_for(silent, critical=False) != quiet.DROP, True)
    check("critical is muted by default", quiet.action_for(silent, critical=True), quiet.MUTE)
    check(
        "keep_critical allows the beep",
        quiet.action_for({**silent, "keep_critical": True}, critical=True),
        quiet.NORMAL,
    )
    quiet.clear()

    quiet.mute(60, quiet.MODE_ALL)
    check("all mode drops a warning", quiet.action_for(silent, critical=False), quiet.DROP)
    check("all mode drops a critical alert", quiet.action_for(silent, critical=True), quiet.DROP)
    check(
        "all mode keeps critical with keep_critical",
        quiet.action_for({**silent, "keep_critical": True}, critical=True),
        quiet.MUTE,
    )
    quiet.clear()

    active = {**dnd, "enabled": True}
    check(
        "schedule mutes during the window",
        quiet.action_for(active, critical=False, now=datetime(2026, 1, 5, 23, 0)),
        quiet.MUTE,
    )
    check(
        "schedule is normal outside the window",
        quiet.action_for(active, critical=False, now=datetime(2026, 1, 5, 12, 0)),
        quiet.NORMAL,
    )

    print("\nstatus text")
    text = quiet.status_text(active, now=datetime(2026, 1, 5, 12, 0))
    check("mentions the schedule", "22:00-07:00" in text, True)
    check("mentions every day", "every day" in text, True)

    quiet.clear()
    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all DND tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
