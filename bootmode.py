"""Coordination between the boot-time monitor and the signed-in tray app.

Windows gives each logon session its own ``Local\\`` mutex namespace, so the
SYSTEM process in session 0 and the user's tray app in session 1 cannot see
each other's single-instance mutex. Three small JSON files in the runtime
folder fill that gap:

* ``HEADLESS_FILE`` - the boot monitor owns the watcher.
* ``UI_FILE``       - the signed-in tray app owns the watcher.
* ``TAKEOVER_FILE`` - the tray asks the boot monitor to stop and hand over.

A PID file is only trusted for the Windows boot that wrote it. Without that
check a file left behind by the previous session could point at a recycled PID
and convince the scheduler that a monitor is still alive.

Everything created here lives under ``paths.DATA_DIR`` and is removed by the
uninstaller together with the rest of the data folder.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
from datetime import datetime
from pathlib import Path

import paths

DETACHED_PROCESS = 0x00000008
CREATE_NO_WINDOW = 0x08000000
# A pid file is stale when its stored boot time differs by more than this.
BOOT_TOLERANCE = 120.0
# A takeover request older than this is ignored even if its pid is reused.
TAKEOVER_MAX_AGE = 120.0

_boot_time: float | None = None
_boot_known = False


def boot_time() -> float | None:
    """Unix time of the last Windows boot, or None when it cannot be read."""
    global _boot_time, _boot_known
    if _boot_known:
        return _boot_time
    _boot_known = True
    if sys.platform != "win32":
        return None
    try:
        import ctypes

        ticks = ctypes.windll.kernel32.GetTickCount64()
        _boot_time = time.time() - (int(ticks) / 1000.0)
    except Exception:  # noqa: BLE001 - coordination must never crash a start
        _boot_time = None
    return _boot_time


def pid_alive(pid: int | None) -> bool:
    """True when a process with this id exists (including one we cannot open).

    ``os.kill(pid, 0)`` is not a liveness probe on Windows: signal 0 is
    ``CTRL_C_EVENT`` there, so Python calls ``GenerateConsoleCtrlEvent`` and
    that raises ``WinError 87`` for an ordinary process. Every live same-user
    process would then look dead. Ask the kernel directly instead.
    """
    if not pid or int(pid) <= 0:
        return False
    pid = int(pid)
    if sys.platform == "win32":
        return _win_pid_alive(pid)
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    except OSError:
        return False
    return True


_kernel32 = None


def _win_pid_alive(pid: int) -> bool:
    """Open the process and wait on it: timeout means it is still running."""
    global _kernel32
    if _kernel32 is None:
        import ctypes
        from ctypes import wintypes

        lib = ctypes.WinDLL("kernel32", use_last_error=True)
        lib.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        lib.OpenProcess.restype = wintypes.HANDLE
        lib.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        lib.WaitForSingleObject.restype = wintypes.DWORD
        lib.CloseHandle.argtypes = [wintypes.HANDLE]
        lib.CloseHandle.restype = wintypes.BOOL
        _kernel32 = lib
    import ctypes

    SYNCHRONIZE = 0x00100000
    ERROR_ACCESS_DENIED = 5
    WAIT_OBJECT_0 = 0x00000000
    WAIT_TIMEOUT = 0x00000102

    handle = _kernel32.OpenProcess(SYNCHRONIZE, False, pid)
    if not handle:
        # Access denied means it exists but we may not touch it. Invalid
        # parameter (87) means there is no such process.
        return ctypes.get_last_error() == ERROR_ACCESS_DENIED
    try:
        result = _kernel32.WaitForSingleObject(handle, 0)
        if result == WAIT_OBJECT_0:
            return False
        if result == WAIT_TIMEOUT:
            return True
        return True  # it exists, even if the wait itself failed
    finally:
        _kernel32.CloseHandle(handle)


def _read(path: Path) -> dict:
    try:
        raw = path.read_text(encoding="utf-8").strip()
    except OSError:
        return {}
    if not raw:
        return {}
    try:
        data = json.loads(raw)
    except (ValueError, TypeError):
        # Older/simple files may contain just the pid.
        try:
            return {"pid": int(raw)}
        except ValueError:
            return {}
    return data if isinstance(data, dict) else {}


def _remove(path: Path) -> None:
    try:
        path.unlink(missing_ok=True)
    except OSError:
        pass


def _stale(path: Path, data: dict) -> bool:
    """True when the file was written before the current Windows boot."""
    boot = boot_time()
    if boot is None:
        return False
    recorded = data.get("boot")
    if isinstance(recorded, (int, float)):
        return abs(float(recorded) - boot) > BOOT_TOLERANCE
    try:
        return path.stat().st_mtime < boot - 5.0
    except OSError:
        return True


def write_pid(path: Path) -> None:
    """Publish this process as the owner of ``path``."""
    paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
    payload = {
        "pid": os.getpid(),
        "started": datetime.now().isoformat(timespec="seconds"),
        "boot": boot_time(),
    }
    temp = path.with_name(path.name + ".tmp")
    temp.write_text(json.dumps(payload), encoding="utf-8")
    os.replace(temp, path)


def owner_pid(path: Path) -> int | None:
    """Return the live owner recorded in ``path`` and clean up stale files."""
    data = _read(path)
    try:
        pid = int(data.get("pid") or 0)
    except (TypeError, ValueError):
        pid = 0
    if pid > 0 and not _stale(path, data) and pid_alive(pid):
        return pid
    if path.exists():
        _remove(path)
    return None


def remove_own(path: Path) -> None:
    """Remove ``path`` only when this process wrote it."""
    try:
        pid = int(_read(path).get("pid") or 0)
    except (TypeError, ValueError):
        pid = 0
    if pid == os.getpid() or not path.exists():
        _remove(path)


def headless_pid() -> int | None:
    return owner_pid(paths.HEADLESS_FILE)


def ui_pid() -> int | None:
    return owner_pid(paths.UI_FILE)


def clear_takeover() -> None:
    _remove(paths.TAKEOVER_FILE)


def takeover_requested() -> bool:
    """True only for a recent request from a process that is still alive."""
    try:
        age = time.time() - paths.TAKEOVER_FILE.stat().st_mtime
    except OSError:
        return False
    if age > TAKEOVER_MAX_AGE:
        clear_takeover()
        return False
    data = _read(paths.TAKEOVER_FILE)
    try:
        pid = int(data.get("pid") or 0)
    except (TypeError, ValueError):
        pid = 0
    if pid and not pid_alive(pid):
        # The tray died before it could take over: keep watching.
        clear_takeover()
        return False
    return True


def request_takeover(timeout: float = 25.0) -> bool:
    """Ask a running boot monitor to stop, and wait for it to go.

    Returns True when no boot monitor is left. The tray must not start a second
    watcher while the headless one is still polling.
    """
    if headless_pid() is None:
        clear_takeover()
        return True
    write_pid(paths.TAKEOVER_FILE)
    deadline = time.monotonic() + max(1.0, float(timeout))
    while time.monotonic() < deadline:
        if headless_pid() is None:
            clear_takeover()
            return True
        time.sleep(0.25)
    clear_takeover()
    return headless_pid() is None


def exit_requested() -> bool:
    """True when the user chose Exit *during this Windows session*.

    An exit flag from before the last reboot is ignored (and removed): a new
    boot is a new start, exactly as the old Run key behaved.
    """
    try:
        stamp = paths.EXIT_FILE.stat().st_mtime
    except OSError:
        return False
    boot = boot_time()
    if boot is not None and stamp < boot - 5.0:
        _remove(paths.EXIT_FILE)
        return False
    return True


def should_start_headless() -> tuple[bool, str]:
    """The whole boot-check policy, pure except for stale-file cleanup."""
    if ui_pid() is not None:
        return False, "ui"
    if headless_pid() is not None:
        return False, "headless"
    if exit_requested():
        return False, "exit"
    return True, "start"


def start_headless() -> bool:
    """Spawn the long-lived ``--boot`` monitor, detached and windowless."""
    if getattr(sys, "frozen", False):
        command = [str(sys.executable)]
    else:
        command = [str(sys.executable), str(paths.INSTALL_DIR / "app.py")]
    command += ["--boot", "--data", str(paths.DATA_DIR)]
    try:
        subprocess.Popen(
            command,
            cwd=str(paths.INSTALL_DIR),
            creationflags=DETACHED_PROCESS | CREATE_NO_WINDOW,
            close_fds=True,
        )
    except OSError as exc:
        note(f"Could not start the boot monitor: {exc}")
        return False
    note("Boot monitor started")
    return True


def note(text: str) -> None:
    """Append one line to ``logs/boot.log``; never fail because of it."""
    try:
        paths.LOG_DIR.mkdir(parents=True, exist_ok=True)
        stamp = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        with (paths.LOG_DIR / "boot.log").open("a", encoding="utf-8") as handle:
            handle.write(f"{stamp}  {text}\n")
    except OSError:
        pass
