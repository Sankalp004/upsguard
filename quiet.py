"""Do-not-disturb for the loud local alarm on this PC.

Two independent ways to keep UPSGuard quiet:

* **Quiet hours** - a schedule in ``notify.dnd`` (for example 22:00-07:00).
  A normal setting that survives restarts.
* **A timed mute** - written to ``runtime/quiet.json`` by the tray menu, the
  settings window or ``/dnd`` in Telegram. It expires on its own, so a
  forgotten mute cannot leave the alarm silent forever.

This only affects the PC's own toast + beep. Telegram alerts are untouched, and
the full-screen warning has its own on/off switch (``desktop_overlay``).

Modes:
  silent - no beep, the toast is still shown
  all    - no beep and no toast (the full-screen warning still follows its
           own setting)
"""

from __future__ import annotations

import json
import re
import time
from datetime import datetime

import paths

MODE_SILENT = "silent"  # no sound, toast still appears
MODE_ALL = "all"  # no sound and no toast
MODES = (MODE_SILENT, MODE_ALL)

# What to do with one local announcement.
NORMAL = "normal"  # exactly as configured
MUTE = "mute"  # show the toast, skip the beep
DROP = "drop"  # skip the announcement entirely

DAY_NAMES = ("Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun")
_DAY_LOOKUP = {
    "mon": 0,
    "monday": 0,
    "tue": 1,
    "tues": 1,
    "tuesday": 1,
    "wed": 2,
    "wednesday": 2,
    "thu": 3,
    "thur": 3,
    "thurs": 3,
    "thursday": 3,
    "fri": 4,
    "friday": 4,
    "sat": 5,
    "saturday": 5,
    "sun": 6,
    "sunday": 6,
}


# --------------------------------------------------------------------------- #
# Schedule
# --------------------------------------------------------------------------- #


def parse_hhmm(value, fallback: int) -> int:
    """Minutes since midnight from ``"22:30"``; fallback on anything odd."""
    match = re.fullmatch(r"\s*(\d{1,2})\s*:\s*(\d{2})\s*", str(value or ""))
    if not match:
        return fallback
    hour, minute = int(match.group(1)), int(match.group(2))
    if 0 <= hour <= 23 and 0 <= minute <= 59:
        return hour * 60 + minute
    return fallback


def format_hhmm(minutes: int) -> str:
    minutes %= 24 * 60
    return f"{minutes // 60:02d}:{minutes % 60:02d}"


def parse_days(value) -> set[int]:
    """Weekdays (0=Mon) from a list, ``"mon,tue"`` or ``"all"``.

    An empty set means every day.
    """
    if value is None or value == "":
        return set()
    if isinstance(value, str) and value.strip().lower() in {"all", "every", "daily"}:
        return set()
    parts = value if isinstance(value, (list, tuple, set)) else re.split(r"[,\s]+", str(value))
    days: set[int] = set()
    for part in parts:
        text = str(part).strip().lower()
        if not text:
            continue
        if text.isdigit() and 0 <= int(text) <= 6:
            days.add(int(text))
        elif text in _DAY_LOOKUP:
            days.add(_DAY_LOOKUP[text])
    return days


def in_schedule(dnd: dict | None, now: datetime | None = None) -> bool:
    """True when ``now`` falls inside the configured quiet-hours window.

    Windows that cross midnight are handled (22:00-07:00), and the weekday test
    uses the day the window *started*, so the small hours of Tuesday belong to
    Monday night.
    """
    dnd = dnd or {}
    if not dnd.get("enabled"):
        return False

    start = parse_hhmm(dnd.get("start"), 22 * 60)
    end = parse_hhmm(dnd.get("end"), 7 * 60)
    if start == end:
        return False  # a zero-length window is "off", not "all day"

    now = now or datetime.now()
    minute = now.hour * 60 + now.minute
    days = parse_days(dnd.get("days"))

    if start < end:
        if not (start <= minute < end):
            return False
        return not days or now.weekday() in days

    # Crosses midnight.
    if minute >= start:
        return not days or now.weekday() in days
    if minute < end:
        started = (now.weekday() - 1) % 7
        return not days or started in days
    return False


def schedule_text(dnd: dict | None) -> str:
    dnd = dnd or {}
    if not dnd.get("enabled"):
        return "Quiet hours off"
    start = parse_hhmm(dnd.get("start"), 22 * 60)
    end = parse_hhmm(dnd.get("end"), 7 * 60)
    days = parse_days(dnd.get("days"))
    when = "every day" if not days else ", ".join(DAY_NAMES[day] for day in sorted(days))
    return f"Quiet hours {format_hhmm(start)}-{format_hhmm(end)} ({when})"


# --------------------------------------------------------------------------- #
# One-off mute
# --------------------------------------------------------------------------- #


def _quiet_path():
    return paths.QUIET_FILE


def load_mute(now: float | None = None) -> tuple[str, float] | None:
    """``(mode, until_epoch)`` while a mute is active, else ``None``.

    ``until`` is 0 for an indefinite mute (until manually cleared).
    """
    now = time.time() if now is None else now
    try:
        raw = _quiet_path().read_text(encoding="utf-8")
        data = json.loads(raw)
    except (OSError, ValueError):
        return None
    if not isinstance(data, dict):
        return None

    mode = str(data.get("mode") or MODE_SILENT).lower()
    if mode not in MODES:
        mode = MODE_SILENT
    try:
        until = float(data.get("until") or 0)
    except (TypeError, ValueError):
        until = 0.0

    if until and until <= now:
        try:
            _quiet_path().unlink()
        except OSError:
            pass
        return None
    return mode, until


def mute(minutes: float | None = None, mode: str = MODE_SILENT) -> float:
    """Silence the PC alarm.

    ``minutes`` of 0/None means until it is cleared by hand. Returns the epoch
    at which the mute ends (0 = never).
    """
    mode = mode if mode in MODES else MODE_SILENT
    until = time.time() + float(minutes) * 60 if minutes else 0.0
    paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
    _quiet_path().write_text(
        json.dumps(
            {
                "mode": mode,
                "until": until,
                "set_at": datetime.now().isoformat(timespec="seconds"),
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )
    return until


def clear() -> None:
    try:
        _quiet_path().unlink()
    except OSError:
        pass


def muted(now: float | None = None) -> bool:
    return load_mute(now) is not None


def mute_text(now: float | None = None) -> str:
    """Human sentence for the tray/Telegram/logs."""
    state = load_mute(now)
    if state is None:
        return "Alarm is on"
    mode, until = state
    what = "silent" if mode == MODE_SILENT else "silenced completely"
    if not until:
        return f"Alarm is {what} until you turn it back on"
    return f"Alarm is {what} until {datetime.fromtimestamp(until):%H:%M}"


# --------------------------------------------------------------------------- #
# Decision used by Monitor.announce
# --------------------------------------------------------------------------- #


def active_mode(dnd: dict | None, now: datetime | None = None) -> str | None:
    """Which quiet mode applies right now, if any."""
    state = load_mute(now.timestamp() if now else None)
    if state is not None:
        return state[0]
    if in_schedule(dnd, now):
        mode = str((dnd or {}).get("mode") or MODE_SILENT).lower()
        return mode if mode in MODES else MODE_SILENT
    return None


def action_for(dnd: dict | None, critical: bool = False, now: datetime | None = None) -> str:
    """How Monitor.announce should treat this alarm: normal, mute or drop."""
    mode = active_mode(dnd, now)
    if mode is None:
        return NORMAL
    keep_critical = bool((dnd or {}).get("keep_critical", False))
    if critical and keep_critical:
        return NORMAL if mode == MODE_SILENT else MUTE
    return MUTE if mode == MODE_SILENT else DROP


def status_text(dnd: dict | None, now: datetime | None = None) -> str:
    """Multi-line summary for /dnd and the settings window."""
    dnd = dnd or {}
    lines = [schedule_text(dnd), mute_text(now.timestamp() if now else None)]
    mode = active_mode(dnd, now)
    if mode == MODE_SILENT:
        lines.append("Right now: silent - no beep, the toast still appears.")
    elif mode == MODE_ALL:
        lines.append("Right now: completely quiet - no beep and no toast.")
    return "\n".join(lines)
