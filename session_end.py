"""Shutdowns UPSGuard did not start itself.

UPSGuard already says goodbye for the power actions it schedules (outage
countdown, /shutdown, /restart, /sleep). This module covers the rest: the Start
menu, Windows Update, `shutdown.exe` run by any app, logoff, and suspend.

Windows broadcasts ``WM_QUERYENDSESSION`` to top-level windows a few seconds
before the session ends, so a message can still leave the house. Message-only
windows do not receive that broadcast, which is why this creates a real (but
hidden) window.

Best effort by design: the deadline is short, so the Telegram send runs on a
daemon thread and the window returns immediately. If the network is already
gone nothing can leave - the exit marker then tells you on the next start that
the PC went down without a clean shutdown.

The marker is a small JSON file in the runtime folder:

    {"clean": false, "reason": "running", "started": "...", "at": "..."}

``at`` is refreshed while the app runs, so an unclean exit can be reported as
"last seen alive at HH:MM" instead of a vague "it crashed".
"""

from __future__ import annotations

import ctypes
import itertools
import json
import logging
import os
import sys
import threading
import time
from datetime import datetime
from pathlib import Path

import paths

log = logging.getLogger("upsguard")

MARKER_NAME = "last-exit.json"

# Window messages / flags we care about.
WM_QUERYENDSESSION = 0x0011
WM_ENDSESSION = 0x0016
WM_POWERBROADCAST = 0x0218
WM_CLOSE = 0x0010
WM_DESTROY = 0x0002
ENDSESSION_LOGOFF = 0x80000000
# Set when an installer asks applications to close so their files can be
# replaced. It is not a machine shutdown and must not produce a farewell.
ENDSESSION_CLOSEAPP = 0x00000001
PBT_APMSUSPEND = 0x0004
PBT_APMRESUMEAUTOMATIC = 0x0012

# How often the "still alive" timestamp is refreshed (seconds).
TOUCH_INTERVAL = 300.0

# Distinguishes window classes of successive watchers in one process. Windows
# keeps the first window procedure it was given for a class name, so reusing a
# name would route messages to a dead watcher.
_CLASS_SEQ = itertools.count(1)


# -- exit marker ------------------------------------------------------------ #


def marker_path() -> Path:
    return paths.RUNTIME_DIR / MARKER_NAME


def read_exit_marker(path: Path | None = None) -> dict | None:
    """Return the marker written by the previous run, or None on a first run."""
    target = path or marker_path()
    try:
        return json.loads(target.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


def write_exit_marker(
    clean: bool,
    reason: str,
    path: Path | None = None,
    new_run: bool = False,
) -> None:
    """Record how this run is ending (or that it is still running).

    ``new_run`` restarts the "running since" clock. Every other write keeps the
    start time of the run it belongs to, so the heartbeat cannot walk that
    timestamp forward.
    """
    target = path or marker_path()
    try:
        previous = read_exit_marker(target) or {}
        now = datetime.now().isoformat(timespec="seconds")
        payload = {
            "clean": bool(clean),
            "reason": str(reason),
            "started": now if new_run else (previous.get("started") or now),
            "at": now,
        }
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps(payload), encoding="utf-8")
    except OSError as exc:
        log.debug("Could not write the exit marker: %s", exc)


def touch_running(path: Path | None = None) -> None:
    """Refresh the 'last seen alive' timestamp only.

    The reason and the start time stay put: this is a heartbeat, not a state
    change.
    """
    marker = read_exit_marker(path)
    if not marker or marker.get("clean"):
        return
    write_exit_marker(False, marker.get("reason") or "running", path)


def mark_exit(reason: str, path: Path | None = None) -> None:
    """Record a transition we already know about.

    A suspend is not a clean end: the PC may never wake up (battery died while
    asleep), so it stays "unclean" until a real shutdown or app exit is seen.
    """
    write_exit_marker(reason != "sleep", reason, path)


def _short_time(value: str | None, with_date: bool = False) -> str:
    if not value:
        return "unknown time"
    try:
        moment = datetime.fromisoformat(value)
    except ValueError:
        return value
    return moment.strftime("%d %b %H:%M" if with_date else "%H:%M")


def short_time(value: str | None, with_date: bool = True) -> str:
    """Public formatter for marker timestamps (used by /last)."""
    return _short_time(value, with_date)


def age_seconds(value: str | None) -> float | None:
    """Seconds since a marker timestamp, or None if it cannot be read."""
    if not value:
        return None
    try:
        moment = datetime.fromisoformat(value)
    except ValueError:
        return None
    return max(0.0, (datetime.now() - moment).total_seconds())


def describe_previous_exit(marker: dict | None) -> str:
    """One line for the startup message: what happened last time.

    Plain text only. Alert bodies are HTML-escaped by the channel, so a tag
    written here would reach the phone literally as "<b>".
    """
    if not marker:
        return ""
    reason = str(marker.get("reason") or "unknown").replace("-", " ")
    if marker.get("clean"):
        return f"Last exit: clean ({reason}) at {_short_time(marker.get('at'), True)}."
    return (
        "Last exit: NO CLEAN SHUTDOWN - power loss or crash. "
        f"Running since {_short_time(marker.get('started'), True)}, "
        f"last seen alive {_short_time(marker.get('at'))}."
    )


# -- the hidden window ------------------------------------------------------ #

if sys.platform == "win32":
    from ctypes import wintypes

    _LRESULT = ctypes.c_ssize_t
    _WNDPROC = ctypes.WINFUNCTYPE(
        _LRESULT, wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM
    )

    class _WNDCLASSEXW(ctypes.Structure):
        _fields_ = [
            ("cbSize", wintypes.UINT),
            ("style", wintypes.UINT),
            ("lpfnWndProc", _WNDPROC),
            ("cbClsExtra", ctypes.c_int),
            ("cbWndExtra", ctypes.c_int),
            ("hInstance", wintypes.HANDLE),
            ("hIcon", wintypes.HANDLE),
            ("hCursor", wintypes.HANDLE),
            ("hbrBackground", wintypes.HANDLE),
            ("lpszMenuName", wintypes.LPCWSTR),
            ("lpszClassName", wintypes.LPCWSTR),
            ("hIconSm", wintypes.HANDLE),
        ]

    _user32 = ctypes.WinDLL("user32", use_last_error=True)
    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

    _user32.RegisterClassExW.argtypes = [ctypes.POINTER(_WNDCLASSEXW)]
    _user32.RegisterClassExW.restype = ctypes.c_ushort
    _user32.CreateWindowExW.argtypes = [
        wintypes.DWORD,
        wintypes.LPCWSTR,
        wintypes.LPCWSTR,
        wintypes.DWORD,
        ctypes.c_int,
        ctypes.c_int,
        ctypes.c_int,
        ctypes.c_int,
        wintypes.HWND,
        wintypes.HANDLE,
        wintypes.HANDLE,
        ctypes.c_void_p,
    ]
    _user32.CreateWindowExW.restype = wintypes.HWND
    _user32.DefWindowProcW.argtypes = [
        wintypes.HWND,
        wintypes.UINT,
        wintypes.WPARAM,
        wintypes.LPARAM,
    ]
    _user32.DefWindowProcW.restype = _LRESULT
    _user32.DestroyWindow.argtypes = [wintypes.HWND]
    _user32.DestroyWindow.restype = wintypes.BOOL
    _user32.PostMessageW.argtypes = [
        wintypes.HWND,
        wintypes.UINT,
        wintypes.WPARAM,
        wintypes.LPARAM,
    ]
    _user32.PostMessageW.restype = wintypes.BOOL
    _user32.PostQuitMessage.argtypes = [ctypes.c_int]
    _user32.PostQuitMessage.restype = None
    _user32.UnregisterClassW.argtypes = [wintypes.LPCWSTR, wintypes.HANDLE]
    _user32.UnregisterClassW.restype = wintypes.BOOL
    _kernel32.GetModuleHandleW.argtypes = [wintypes.LPCWSTR]
    _kernel32.GetModuleHandleW.restype = wintypes.HANDLE


def reason_for_query_end(lparam: int) -> str:
    """'logoff', 'closeapp' for an installer, otherwise 'shutdown'."""
    value = (int(lparam) & 0xFFFFFFFF)
    if value & ENDSESSION_LOGOFF:
        return "logoff"
    if value & ENDSESSION_CLOSEAPP:
        return "closeapp"
    return "shutdown"


class _SessionEndWatcher:
    """Creates the hidden window and pumps its messages on a daemon thread."""

    def __init__(self, on_end, on_cancel=None) -> None:
        self._on_end = on_end
        self._on_cancel = on_cancel
        self._fired: set[str] = set()
        self._ended = False
        # Matches a close-for-update query with its WM_ENDSESSION follow-up.
        self._close_app_query = False
        self._lock = threading.Lock()
        self._thread: threading.Thread | None = None
        self._hwnd = None
        self._ready = threading.Event()
        self._wndproc_ref = None  # keep the callback alive
        self._class_name: str | None = None
        self._instance = None

    def start(self) -> bool:
        if sys.platform != "win32":
            return False
        if self._thread and self._thread.is_alive():
            return True
        self._thread = threading.Thread(
            target=self._run, daemon=True, name="session-end-watch"
        )
        self._thread.start()
        self._ready.wait(2.0)
        return self._hwnd is not None

    def stop(self) -> None:
        hwnd, self._hwnd = self._hwnd, None
        if hwnd:
            try:
                _user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            except Exception:  # noqa: BLE001 - shutting down anyway
                pass
        thread, self._thread = self._thread, None
        if thread and thread.is_alive():
            thread.join(timeout=2.0)
        # Drop the class so a later start() registers a fresh one. If the window
        # has not gone yet Windows refuses; the class then simply lingers, which
        # is harmless because the next start uses a new name.
        if sys.platform == "win32" and self._class_name:
            try:
                _user32.UnregisterClassW(self._class_name, self._instance or 0)
            except Exception:  # noqa: BLE001 - best effort
                pass
            self._class_name = None

    # -- internals ---------------------------------------------------------- #

    def _fire(self, reason: str) -> None:
        with self._lock:
            if reason in self._fired:
                return
            if reason != "sleep" and self._ended:
                # WM_QUERYENDSESSION is followed by WM_ENDSESSION: one message.
                return
            self._fired.add(reason)
            if reason != "sleep":
                self._ended = True
        # The marker is written here, synchronously, so the next boot knows how
        # this run ended even if Windows kills the process a moment later.
        mark_exit(reason)
        log.warning("Windows is ending the session (%s)", reason)
        # Deliberately synchronous: Windows may terminate this process as soon
        # as the window procedure returns, so a background send would be cut off
        # mid-request. The callback bounds its own time.
        self._deliver(reason)

    def _deliver(self, reason: str) -> None:
        try:
            self._on_end(reason)
        except Exception:  # noqa: BLE001 - never block a shutdown on a message
            log.exception("Could not report the session end")

    def _cancelled(self) -> None:
        """A shutdown was announced and then aborted (another app blocked it)."""
        with self._lock:
            self._ended = False
            self._fired.discard("shutdown")
            self._fired.discard("logoff")
        # Back to "running": the PC is still here, so the marker must not keep
        # claiming a clean end - that would hide a later crash. The start time
        # is preserved because this is the same run.
        write_exit_marker(False, "running")
        log.warning("Windows cancelled the shutdown - UPSGuard keeps watching")
        if self._on_cancel is None:
            return
        try:
            self._on_cancel()
        except Exception:  # noqa: BLE001 - never block a shutdown on a message
            log.exception("Could not handle the cancelled shutdown")

    def _wndproc(self, hwnd, msg, wparam, lparam):  # noqa: ANN001 - ctypes callback
        try:
            if msg == WM_QUERYENDSESSION:
                if reason_for_query_end(lparam) == "closeapp":
                    # Inno Setup and similar updaters close applications to
                    # replace their files. That is not a power event.
                    self._close_app_query = True
                    log.info("Close requested by an installer - no shutdown announced")
                    return 1
                self._close_app_query = False
                self._fire(reason_for_query_end(lparam))
                return 1
            if msg == WM_ENDSESSION:
                if self._close_app_query:
                    self._close_app_query = False
                    return 0
                if wparam:
                    self._fire("shutdown")
                else:
                    self._cancelled()
                return 0
            if msg == WM_POWERBROADCAST:
                if wparam == PBT_APMSUSPEND:
                    self._fire("sleep")
                elif wparam == PBT_APMRESUMEAUTOMATIC:
                    with self._lock:
                        self._fired.discard("sleep")
                return 1
            if msg == WM_CLOSE:
                _user32.DestroyWindow(hwnd)
                return 0
            if msg == WM_DESTROY:
                _user32.PostQuitMessage(0)
                return 0
        except Exception:  # noqa: BLE001 - a broken callback must not hang Windows
            log.exception("Session-end window callback failed")
        return _user32.DefWindowProcW(hwnd, msg, wparam, lparam)

    def _run(self) -> None:
        if sys.platform != "win32":
            return
        class_name = f"UPSGuardSessionEnd-{os.getpid()}-{next(_CLASS_SEQ)}"
        try:
            instance = _kernel32.GetModuleHandleW(None)
            self._wndproc_ref = _WNDPROC(self._wndproc)
            wc = _WNDCLASSEXW()
            wc.cbSize = ctypes.sizeof(_WNDCLASSEXW)
            wc.lpfnWndProc = self._wndproc_ref
            wc.hInstance = instance
            wc.lpszClassName = class_name
            self._class_name = class_name
            self._instance = instance
            if not _user32.RegisterClassExW(ctypes.byref(wc)):
                log.warning(
                    "Could not register the session-end window (error %s)",
                    ctypes.get_last_error(),
                )
                return
            hwnd = _user32.CreateWindowExW(
                0, class_name, "UPSGuard", 0, 0, 0, 0, 0, None, None, instance, None
            )
            if not hwnd:
                log.warning(
                    "Could not create the session-end window (error %s)",
                    ctypes.get_last_error(),
                )
                return
            self._hwnd = hwnd
            self._ready.set()
            msg = wintypes.MSG()
            while _user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
                _user32.TranslateMessage(ctypes.byref(msg))
                _user32.DispatchMessageW(ctypes.byref(msg))
        except Exception:  # noqa: BLE001 - monitoring must survive this
            log.exception("Session-end watcher stopped")
        finally:
            self._ready.set()


_WATCHER: _SessionEndWatcher | None = None


def start(on_end, on_cancel=None) -> bool:
    """Start watching for Windows-initiated shutdowns (idempotent)."""
    global _WATCHER
    if sys.platform != "win32":
        return False
    if _WATCHER is None:
        _WATCHER = _SessionEndWatcher(on_end, on_cancel)
    return _WATCHER.start()


def stop() -> None:
    global _WATCHER
    watcher, _WATCHER = _WATCHER, None
    if watcher is not None:
        watcher.stop()


def is_running() -> bool:
    return bool(_WATCHER and _WATCHER._hwnd)  # noqa: SLF001 - diagnostic only
