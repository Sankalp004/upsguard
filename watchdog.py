"""Windowless watchdog: restart UPSGuard if it has silently stopped.

Run by the ``UPSGuard-Watchdog`` scheduled task as ``UPSGuard.exe --watchdog``
every five minutes. Because it is the same GUI-subsystem exe, the check itself
never opens a console window - unlike the ``powershell.exe`` launcher it
replaced.

It exits quietly in the normal cases (app running, user asked to exit). Only a
restart writes to ``logs/watchdog.log``, so the file stays a history of real
events instead of a ticker.

A running-but-frozen app is not restarted: telling "frozen" apart from "busy"
without false alarms is more guessing than a watchdog should do.
"""

from __future__ import annotations

import subprocess
import sys
from datetime import datetime

import paths

DETACHED_PROCESS = 0x00000008
CREATE_NO_WINDOW = 0x08000000


def _note(text: str) -> None:
    """Append one line to the watchdog log; never fail because of it."""
    try:
        paths.LOG_DIR.mkdir(parents=True, exist_ok=True)
        stamp = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        with (paths.LOG_DIR / "watchdog.log").open("a", encoding="utf-8") as handle:
            handle.write(f"{stamp}  {text}\n")
    except OSError:
        pass


def instance_running() -> bool:
    """True when another UPSGuard already owns the single-instance mutex."""
    if sys.platform != "win32":
        return False
    try:
        import ctypes

        kernel32 = ctypes.windll.kernel32
        handle = kernel32.CreateMutexW(None, False, paths.single_instance_name())
        if not handle:
            return False  # cannot tell - assume it is alive rather than double-start
        try:
            return kernel32.GetLastError() == 183  # ERROR_ALREADY_EXISTS
        finally:
            kernel32.CloseHandle(handle)
    except OSError:
        return False


def decide(exit_requested: bool, running: bool, exe_exists: bool) -> str:
    """The whole policy, kept pure so it can be tested without side effects."""
    if not exe_exists:
        return "skip=no-exe"
    if exit_requested:
        return "skip=exit-requested"
    if running:
        return "skip=running"
    return "start"


def run() -> int:
    exe = paths.INSTALL_DIR / "UPSGuard.exe"
    decision = decide(
        paths.EXIT_FILE.exists(),
        instance_running(),
        exe.exists(),
    )
    if decision != "start":
        return 0
    try:
        subprocess.Popen(
            [str(exe), "--tray"],
            cwd=str(exe.parent),
            creationflags=DETACHED_PROCESS | CREATE_NO_WINDOW,
            close_fds=True,
        )
    except OSError as exc:
        _note(f"Could not restart UPSGuard: {exc}")
        return 0
    _note("UPSGuard was not running - restarted it")
    return 0
