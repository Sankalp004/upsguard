"""Regression tests for the cached scheduled-task state.

pystray rebuilds the tray menu every two seconds and evaluates each item's
``checked`` callback. Doing a live ``schtasks.exe /Query`` there started
thousands of console processes a day and occasionally produced a
0xc0000142 ("Application Error") dialog. The menu must only read a cache.

    python tools/test_task_state.py

No real scheduled task is touched: ``_schtasks`` is stubbed.
"""

from __future__ import annotations

import subprocess
import sys
import types
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

import actions  # noqa: E402
import trayapp  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


EXISTING = {actions.REPAIR_TASK, actions.WATCHDOG_TASK}
calls: list[tuple[str, ...]] = []


def fake_schtasks(*args: str, **kwargs) -> subprocess.CompletedProcess:
    calls.append(args)
    name = args[args.index("/TN") + 1] if "/TN" in args else ""
    return subprocess.CompletedProcess(args, 0 if name in EXISTING else 1)


original_schtasks = actions._schtasks
actions._schtasks = fake_schtasks

try:
    print("cache behaviour")
    actions._task_state.clear()
    check("an empty cache never starts a process", calls, [])
    check("unknown tasks read as absent", actions.task_state(actions.BOOT_TASK), False)
    check("reading the cache still starts nothing", calls, [])

    actions.remember_task_state(actions.BOOT_TASK, True)
    check("a remembered state is visible", actions.task_state(actions.BOOT_TASK), True)
    check("remembering starts nothing", calls, [])

    del calls[:]
    states = actions.refresh_task_state()
    check("one refresh queries each of the four tasks", len(calls), 4)
    check("the refresh publishes the real states", states, {
        actions.REPAIR_TASK: True,
        actions.AUTOSTART_TASK: False,
        actions.BOOT_TASK: False,
        actions.WATCHDOG_TASK: True,
    })
    check("a cache read starts nothing", actions.task_state(actions.REPAIR_TASK), True)
    check("still nothing after reading", len(calls), 4)

    print("\nmenu callbacks")
    # Build the real menu, then do what pystray does: evaluate checked, visible
    # and enabled for every item. Any live query must fail this test.
    def forbidden(*args: str, **kwargs):
        raise AssertionError(f"menu callback started schtasks: {args}")

    actions._schtasks = forbidden
    original_setup = actions.elevated_setup_available
    original_watchdog = actions.watchdog_available
    actions.elevated_setup_available = lambda: True
    actions.watchdog_available = lambda: True
    try:
        app = object.__new__(trayapp.TrayApp)
        app.monitor = types.SimpleNamespace(
            timer_enabled=False,
            overlay_enabled=False,
            dnd={},
            delay=0,
            state=None,
            paused=False,
        )
        menu = app._build_menu()

        count = 0

        def walk(items) -> None:
            global count
            for item in items:
                if item is trayapp.pystray.Menu.SEPARATOR:
                    continue
                if item.submenu:
                    walk(item.submenu)
                    continue
                # Exactly what pystray's _create_menu_item reads.
                item.checked
                item.visible
                item.enabled
                count += 1

        walk(menu)
        check("the menu has checkable items", count > 5, True)
    finally:
        actions.elevated_setup_available = original_setup
        actions.watchdog_available = original_watchdog
        actions._schtasks = fake_schtasks

    print("\nmenu wiring")
    text = (ROOT / "trayapp.py").read_text(encoding="utf-8")
    for name in ("repair", "autostart", "boot", "watchdog"):
        check(
            f"the {name} checkmark reads the cache",
            f"actions.task_state(actions.{name.upper()}_TASK)" in text,
        )
    check(
        "no live task query remains in the menu",
        "checked=lambda item: actions.repair_task_installed()" not in text
        and "checked=lambda item: actions.autostart_task_installed()" not in text
        and "checked=lambda item: actions.boot_task_installed()" not in text
        and "checked=lambda item: actions.watchdog_task_installed()" not in text,
    )
    check(
        "the tray starts the refresher",
        "actions.start_task_state_refresher()" in text,
    )
finally:
    actions._schtasks = original_schtasks

print()
if failures:
    print(f"{len(failures)} task-state test(s) failed")
    raise SystemExit(1)
print("all task-state tests passed")
