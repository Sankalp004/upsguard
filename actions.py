"""Side effects for UPSGuard: notifications, auto-save settings, power actions."""

from __future__ import annotations

import json
import logging
import os
import shutil
import subprocess
import sys
import threading
import time
from datetime import datetime
from pathlib import Path

import paths

CREATE_NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0
NOTIFY_SCRIPT = paths.RESOURCE_DIR / "notify.ps1"
# Scheduled-task based stream repair. The scripts live next to the exe so the
# task has a stable path (the bundled _MEIPASS dir changes every run).
REPAIR_TASK = "UPSGuard-StreamFix"
AUTOSTART_TASK = "UPSGuard-AutoStart"
WATCHDOG_TASK = "UPSGuard-Watchdog"
# SYSTEM task that runs --boot-check at startup and every five minutes. Created
# by elevated-setup.ps1 (it needs administrator rights); removed by the same
# script on uninstall.
BOOT_TASK = "UPSGuard-Boot"
REPAIR_SCRIPT = paths.INSTALL_DIR / "streamfix.ps1"
SETUP_SCRIPT = paths.INSTALL_DIR / "elevated-setup.ps1"
REPAIR_RESULT = paths.INSTALL_DIR / "streamfix-result.txt"

log = logging.getLogger("upsguard")

_notifier = None


def set_notifier(callback) -> None:
    """Route notifications to a UI (the tray icon) instead of PowerShell."""
    global _notifier
    _notifier = callback


def notify(title: str, message: str, beep_seconds: int = 0, level: str = "Warning") -> None:
    """Show a Windows notification without blocking the monitoring loop."""
    if _notifier is not None:
        try:
            _notifier(title, message, beep_seconds, level)
        except Exception as exc:  # noqa: BLE001 - a bad toast must not stop the watcher
            log.warning("Notifier failed: %s", exc)
        return
    if sys.platform != "win32" or not NOTIFY_SCRIPT.exists():
        log.info("NOTIFY [%s] %s: %s", level, title, message)
        return
    cmd = [
        "powershell",
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy",
        "Bypass",
        "-WindowStyle",
        "Hidden",
        "-File",
        str(NOTIFY_SCRIPT),
        "-Title",
        title,
        "-Message",
        " ".join(message.split()),
        "-Level",
        level,
        "-BeepSeconds",
        str(max(0, int(beep_seconds))),
    ]
    try:
        subprocess.Popen(
            cmd,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            creationflags=CREATE_NO_WINDOW,
        )
    except OSError as exc:
        log.warning("Could not show notification: %s", exc)


# --------------------------------------------------------------------------- #
# Power actions
# --------------------------------------------------------------------------- #


def schedule_power(mode: str, delay_seconds: int, comment: str = "") -> int:
    """Ask Windows to shut down or restart later. Cancellable with `shutdown /a`.

    Windows owns the timer here, so the request survives UPSGuard exiting or the
    session dropping - which is exactly what a remote command needs.
    """
    flag = "/r" if (mode or "").lower() == "restart" else "/s"
    cmd = ["shutdown", flag, "/t", str(max(10, int(delay_seconds)))]
    if comment:
        cmd += ["/c", comment[:500]]
    log.warning("Scheduling %s in %ss: %s", mode, delay_seconds, " ".join(cmd))
    try:
        done = subprocess.run(cmd, timeout=30, creationflags=CREATE_NO_WINDOW)
        return done.returncode
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.error("Could not schedule the power action: %s", exc)
        return 1


def system_shutdown(
    mode: str = "shutdown",
    delay_seconds: int = 30,
    comment: str = "",
    force: bool = False,
) -> int:
    """Ask Windows to power down. Returns the process exit code."""
    mode = (mode or "shutdown").lower()
    if mode == "hibernate":
        cmd = ["shutdown", "/h"]
    elif mode == "sleep":
        # Suspend; if hibernation is enabled this may hibernate instead.
        cmd = ["rundll32.exe", "powrprof.dll,SetSuspendState", "0,1,0"]
    else:
        cmd = ["shutdown", "/s", "/t", str(max(0, int(delay_seconds)))]
        if comment:
            cmd += ["/c", comment[:500]]
        if force:
            cmd.append("/f")

    log.warning("Executing power action: %s", " ".join(cmd))
    try:
        done = subprocess.run(cmd, timeout=30, creationflags=CREATE_NO_WINDOW)
        return done.returncode
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.error("Power action failed: %s", exc)
        return 1


def cancel_pending_shutdown() -> None:
    """Abort a shutdown.exe countdown that has already been requested."""
    try:
        subprocess.run(
            ["shutdown", "/a"],
            capture_output=True,
            timeout=15,
            creationflags=CREATE_NO_WINDOW,
        )
    except (OSError, subprocess.TimeoutExpired):
        pass


# --------------------------------------------------------------------------- #
# Terminal sessions (RDP watchdog for game-streaming hosts)
# --------------------------------------------------------------------------- #


def _hidden_run(cmd: list[str], timeout: float = 15.0) -> subprocess.CompletedProcess:
    return subprocess.run(
        cmd,
        capture_output=True,
        text=True,
        timeout=timeout,
        creationflags=CREATE_NO_WINDOW,
    )


def terminal_sessions() -> list[dict]:
    """Snapshot of Windows terminal sessions, parsed from `qwinsta`.

    Each row is {"id", "name", "user", "state", "kind"} where kind is one of
    rdp / console / services / other. Listener rows (id >= 65536) are ports,
    not sessions, and are dropped. Returns [] off Windows or on failure.
    """
    if sys.platform != "win32":
        return []
    try:
        done = _hidden_run(["qwinsta.exe"], timeout=15)
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.warning("Could not list terminal sessions: %s", exc)
        return []
    sessions: list[dict] = []
    for line in done.stdout.splitlines()[1:]:  # first line is the header
        tokens = line.split()
        id_at = next((i for i, tok in enumerate(tokens) if tok.isdigit()), None)
        if id_at is None or id_at == 0:
            continue
        session_id = int(tokens[id_at])
        if session_id >= 65536:
            continue
        name = tokens[0].lstrip(">")
        lowered = name.lower()
        if lowered.startswith("rdp-tcp#"):
            kind = "rdp"
        elif lowered == "console":
            kind = "console"
        elif lowered == "services":
            kind = "services"
        else:
            kind = "other"
        sessions.append(
            {
                "id": session_id,
                "name": name,
                "user": tokens[id_at - 1] if id_at >= 2 else "",
                "state": tokens[id_at + 1] if id_at + 1 < len(tokens) else "",
                "kind": kind,
            }
        )
    return sessions


def active_rdp_sessions() -> list[dict]:
    """RDP client sessions currently connected (state Active)."""
    return [
        s
        for s in terminal_sessions()
        if s["kind"] == "rdp" and s["state"].lower() == "active"
    ]


def disconnect_rdp_sessions() -> tuple[list[int], list[str]]:
    """Gracefully disconnect every Active RDP session.

    `tsdiscon` closes the remote-desktop connection but keeps the session and
    its apps alive (state becomes Disc), unlike `logoff` which kills them.
    Returns (disconnected session ids, error strings).
    """
    disconnected: list[int] = []
    errors: list[str] = []
    for session in active_rdp_sessions():
        try:
            result = _hidden_run(["tsdiscon.exe", str(session["id"])], timeout=15)
        except (OSError, subprocess.TimeoutExpired) as exc:
            errors.append(f"session {session['id']}: {exc}")
            continue
        if result.returncode == 0:
            disconnected.append(session["id"])
            continue
        detail = (result.stderr or result.stdout or "").strip().splitlines()
        reason = detail[-1] if detail else f"exit code {result.returncode}"
        errors.append(f"session {session['id']}: {reason}")
    return disconnected, errors


def _schtasks(*args: str, timeout: float = 15.0) -> subprocess.CompletedProcess:
    return _hidden_run(["schtasks.exe", *args], timeout=timeout)


def _query_task(task_name: str) -> bool:
    """True when the task exists. Starts one schtasks.exe; never call from a menu."""
    try:
        return _schtasks("/Query", "/TN", task_name).returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


def repair_task_installed() -> bool:
    return _query_task(REPAIR_TASK)


def autostart_task_installed() -> bool:
    return _query_task(AUTOSTART_TASK)


def boot_task_installed() -> bool:
    return _query_task(BOOT_TASK)


# pystray rebuilds the tray menu every two seconds and evaluates each item's
# ``checked`` callback while doing so. Querying schtasks from those callbacks
# started four console processes every two seconds - and occasionally one failed
# to initialise (STATUS_DLL_INIT_FAILED, 0xc0000142) and popped a modal error
# over the desktop. Menu callbacks now read this cached snapshot; one background
# thread refreshes it.
_TASK_NAMES = (REPAIR_TASK, AUTOSTART_TASK, BOOT_TASK, WATCHDOG_TASK)
_TASK_STATE_INTERVAL = 60.0
_task_state: dict[str, bool] = {}
_task_state_lock = threading.Lock()
_task_state_thread: threading.Thread | None = None


def task_state(task_name: str, default: bool = False) -> bool:
    """Last known task state. Never starts a process."""
    with _task_state_lock:
        return _task_state.get(task_name, default)


def remember_task_state(task_name: str, installed: bool) -> None:
    """Publish a state we just caused, so the menu updates immediately."""
    with _task_state_lock:
        _task_state[task_name] = installed


def refresh_task_state() -> dict[str, bool]:
    """Query every task once and publish the result."""
    states = {name: _query_task(name) for name in _TASK_NAMES}
    with _task_state_lock:
        _task_state.update(states)
    return states


def _task_state_loop(interval: float) -> None:
    while True:
        try:
            refresh_task_state()
        except Exception as exc:  # noqa: BLE001 - the cache must keep going
            log.warning("Could not refresh the scheduled-task state: %s", exc)
        time.sleep(interval)


def start_task_state_refresher(interval: float = _TASK_STATE_INTERVAL) -> None:
    """Keep the cached task states fresh from one background thread."""
    global _task_state_thread
    if sys.platform != "win32":
        return
    with _task_state_lock:
        if _task_state_thread is not None and _task_state_thread.is_alive():
            return
        _task_state_thread = threading.Thread(
            target=_task_state_loop,
            args=(max(5.0, float(interval)),),
            name="task-state",
            daemon=True,
        )
        _task_state_thread.start()


def watchdog_script() -> Path:
    return paths.INSTALL_DIR / "watchdog.ps1"


def watchdog_entry() -> str | None:
    """The task command, or None when this copy has no usable launcher.

    The installed app uses its own exe with ``--watchdog``: windowed, so the
    five-minute check never flashes a console. A development checkout has no
    such exe, so it falls back to ``watchdog.ps1`` for manual testing.
    """
    exe = paths.INSTALL_DIR / "UPSGuard.exe"
    if exe.exists():
        return f'"{exe}" --watchdog'
    script = watchdog_script()
    if script.exists():
        return (
            "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden "
            f'-File "{script}"'
        )
    return None


def watchdog_available() -> bool:
    return watchdog_entry() is not None


def watchdog_task_installed() -> bool:
    return _query_task(WATCHDOG_TASK)


def install_watchdog_task(interval_minutes: int = 5) -> bool:
    """Register a per-user task that restarts UPSGuard if it disappears.

    No elevation: the task runs in the user's own session with their own rights,
    which is exactly where the tray app lives. /IT keeps it out of a session
    where this user is not signed in - starting a tray icon there is pointless.
    """
    action = watchdog_entry()
    if not action:
        log.warning("No watchdog launcher next to the install; not installing")
        return False
    try:
        result = _schtasks(
            "/Create",
            "/TN",
            WATCHDOG_TASK,
            "/TR",
            action,
            "/SC",
            "MINUTE",
            "/MO",
            str(max(1, int(interval_minutes))),
            "/IT",
            "/F",
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.warning("Could not register the watchdog task: %s", exc)
        return False
    if result.returncode != 0:
        log.warning(
            "schtasks refused the watchdog task (exit %s): %s %s",
            result.returncode,
            (result.stdout or "").strip(),
            (result.stderr or "").strip(),
        )
        return False
    log.warning("Watchdog task installed (%s min interval)", interval_minutes)
    remember_task_state(WATCHDOG_TASK, True)
    return True


def remove_watchdog_task() -> bool:
    try:
        result = _schtasks("/Delete", "/TN", WATCHDOG_TASK, "/F")
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.warning("Could not remove the watchdog task: %s", exc)
        return False
    if result.returncode != 0 and watchdog_task_installed():
        log.warning("schtasks could not delete the watchdog task")
        return False
    log.warning("Watchdog task removed")
    remember_task_state(WATCHDOG_TASK, False)
    return True


def run_streamfix_task() -> str | None:
    """Trigger the elevated helper-kill task. Returns its report, or None.

    None means the task is not installed (caller should fall back to a direct
    kill, which only works when UPSGuard itself is elevated).
    """
    if not repair_task_installed():
        return None
    try:
        REPAIR_RESULT.unlink(missing_ok=True)
    except OSError:
        pass
    try:
        _schtasks("/Run", "/TN", REPAIR_TASK)
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.warning("Could not trigger the stream-repair task: %s", exc)
        return "task-trigger-failed"
    deadline = time.time() + 20
    while time.time() < deadline:
        try:
            if REPAIR_RESULT.exists():
                text = REPAIR_RESULT.read_text(encoding="utf-8", errors="replace").strip()
                return text or "none"
        except OSError:
            pass
        time.sleep(0.5)
    return "task-timeout"


def elevated_setup_available() -> bool:
    return SETUP_SCRIPT.exists()


def launch_elevated_setup(mode: str = "install-streamfix") -> bool:
    """Run elevated-setup.ps1 through a UAC prompt (ShellExecute runas)."""
    if not elevated_setup_available():
        return False
    try:
        import ctypes

        args = (
            f'-NoProfile -ExecutionPolicy Bypass -File "{SETUP_SCRIPT}" '
            f'-Mode {mode} -DataDir "{paths.DATA_DIR}"'
        )
        rc = ctypes.windll.shell32.ShellExecuteW(
            None, "runas", "powershell.exe", args, None, 0
        )
        # ShellExecute returns >32 on success, <=32 (e.g. 1223 = declined) on failure.
        return int(rc) > 32
    except Exception as exc:  # noqa: BLE001
        log.warning("Could not launch elevated setup: %s", exc)
        return False


def relaunch_elevated() -> bool:
    """Queue an elevated relaunch of this exe after we exit (UAC prompt)."""
    try:
        subprocess.Popen(
            [
                "powershell.exe",
                "-NoProfile",
                "-WindowStyle",
                "Hidden",
                "-Command",
                "Start-Sleep -Milliseconds 1500; "
                f"Start-Process -FilePath '{sys.executable}' -ArgumentList '--tray' -Verb RunAs",
            ],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            creationflags=CREATE_NO_WINDOW,
        )
        return True
    except OSError as exc:
        log.warning("Could not queue the elevated relaunch: %s", exc)
        return False


def misplaced_stream_helpers() -> dict:
    """Find Sunshine-family helper processes running outside the console session.

    Game-streaming hosts (Sunshine/Vibepollo/Apollo) spawn per-session helpers.
    If one lands inside an RDP session it loses its pipe to the console-side
    server and spins on errors - the classic 'stream keeps dropping' bug.

    Returns {"expected": session id or None, "helpers": [{"pid","name","session"}]}.
    """
    report = {"expected": None, "helpers": []}
    if sys.platform != "win32":
        return report

    expected = next(
        (s["id"] for s in terminal_sessions() if s["kind"] == "console"), None
    )

    ps = (
        "Get-Process | Where-Object { $_.Name -like 'sunshine*' } | "
        "Select-Object Name,Id,SessionId | ConvertTo-Json -Compress"
    )
    try:
        done = _hidden_run(
            [
                "powershell.exe",
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                ps,
            ],
            timeout=20,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.warning("Could not list sunshine processes: %s", exc)
        return report
    if done.returncode != 0 or not done.stdout.strip():
        return report
    try:
        raw = json.loads(done.stdout)
    except json.JSONDecodeError:
        return report
    procs = raw if isinstance(raw, list) else [raw]

    # The console session owns the real streaming server; helpers anywhere else
    # are orphans. Prefer the console session id, else sunshine.exe's own.
    main = next((p for p in procs if p.get("Name") == "sunshine"), None)
    expected = expected if expected is not None else (main or {}).get("SessionId")
    report["expected"] = expected
    if expected is None:
        return report
    for proc in procs:
        name = str(proc.get("Name") or "")
        if "helper" not in name.lower():
            continue
        if proc.get("SessionId") != expected:
            report["helpers"].append(
                {
                    "pid": proc.get("Id"),
                    "name": name,
                    "session": proc.get("SessionId"),
                }
            )
    return report


# Commands an exec session may run while read-only mode is on. Anything not
# listed (and anything using redirection or & chaining) is refused, so a
# stray "shutdown /s" cannot slip through.
READONLY_COMMANDS = {
    "arp", "assoc", "cacls", "cd", "chcp", "choice", "clip", "color", "comp",
    "compact", "convert", "copy", "date", "defrag", "del", "dir", "diskcomp",
    "diskcopy", "diskpart", "doskey", "driverquery", "echo", "endlocal",
    "erase", "fc", "find", "findstr", "finger", "for", "format", "ftp", "ftype",
    "getmac", "gpresult", "gpupdate", "help", "hostname", "ipconfig", "label",
    "md", "mkdir", "mklink", "mode", "more", "mount", "move", "nbtstat",
    "net", "netstat", "nslookup", "ntbackup", "ntsd", "openfiles", "path",
    "pathping", "pause", "ping", "popd", "print", "prompt", "pushd", "qprocess",
    "query", "qwinsta", "quser", "rd", "recover", "reg", "rem", "rename",
    "replace", "rmdir", "route", "rpcinfo", "schtasks", "secedit", "set",
    "setlocal", "shift", "shutdown", "sort", "start", "subst", "systeminfo",
    "tasklist", "taskkill", "telnet", "time", "timeout", "title", "tracert",
    "tree", "type", "ver", "verify", "vol", "where", "whoami", "xcopy",
}
# The safe subset: pure inspection, no writes, no chaining tricks.
READONLY_SAFE = {
    "arp", "driverquery", "fc", "find", "findstr", "getmac", "gpresult",
    "help", "hostname", "ipconfig", "nbtstat", "netstat", "nslookup",
    "openfiles", "pathping", "ping", "qprocess", "query", "qwinsta", "quser",
    "systeminfo", "tasklist", "tracert", "tree", "type", "ver", "vol", "where",
    "whoami", "comp",
}


def is_readonly_command(command: str) -> bool:
    """True when every pipeline segment starts with a known read-only command.

    Rejects redirection (>, <) and chaining (&) up front, then checks the first
    token of each |-separated segment against READONLY_SAFE.
    """
    cmd = (command or "").strip()
    if not cmd or ">" in cmd or "<" in cmd or "&" in cmd:
        return False
    for segment in cmd.split("|"):
        token = segment.strip().split(None, 1)[0].lower() if segment.strip() else ""
        if token not in READONLY_SAFE:
            return False
    return True


def run_shell(command: str, timeout: float = 30.0) -> tuple[int, str]:
    """Run a shell command and return (exit code, combined stdout+stderr).

    Used by the owner-only /run Telegram command. Exit code -1 means the
    command itself could not be run or timed out.
    """
    try:
        done = subprocess.run(
            command,
            shell=True,
            capture_output=True,
            text=True,
            timeout=timeout,
            creationflags=CREATE_NO_WINDOW,
        )
        return done.returncode, (done.stdout or "") + (done.stderr or "")
    except subprocess.TimeoutExpired as exc:
        out = ""
        for chunk in (exc.stdout, exc.stderr):
            if not chunk:
                continue
            out += chunk if isinstance(chunk, str) else chunk.decode("utf-8", "replace")
        return -1, out + f"\n[timed out after {int(timeout)}s]"
    except OSError as exc:
        return -1, str(exc)


def kill_processes(pids: list[int]) -> list[str]:
    """Force-kill PIDs. Returns a list of error strings (empty = all killed)."""
    errors: list[str] = []
    for pid in pids:
        try:
            result = _hidden_run(["taskkill.exe", "/PID", str(pid), "/F"], timeout=15)
        except (OSError, subprocess.TimeoutExpired) as exc:
            errors.append(f"pid {pid}: {exc}")
            continue
        if result.returncode != 0:
            detail = (result.stderr or result.stdout or "").strip().splitlines()
            errors.append(f"pid {pid}: {detail[-1] if detail else 'failed'}")
    return errors


def run_hook(command: str, timeout: float = 120.0) -> bool:
    """Run a user-supplied pre-shutdown command (e.g. an app-specific save)."""
    log.info("Running pre-shutdown hook: %s", command)
    try:
        done = subprocess.run(
            command,
            shell=True,
            timeout=timeout,
            creationflags=CREATE_NO_WINDOW,
        )
        if done.returncode != 0:
            log.warning("Hook exited with %s", done.returncode)
            return False
        return True
    except (OSError, subprocess.TimeoutExpired) as exc:
        log.warning("Hook failed: %s", exc)
        return False


# --------------------------------------------------------------------------- #
# Auto-save helpers
# --------------------------------------------------------------------------- #

VSCODE_SETTINGS = [
    Path(os.environ.get("APPDATA", "")) / "Code" / "User" / "settings.json",
    Path(os.environ.get("APPDATA", "")) / "Code - Insiders" / "User" / "settings.json",
    Path(os.environ.get("APPDATA", "")) / "Cursor" / "User" / "settings.json",
    Path(os.environ.get("APPDATA", "")) / "VSCodium" / "User" / "settings.json",
]

AUTOSAVE_KEYS = {
    "files.autoSave": "afterDelay",
    "files.autoSaveDelay": 2000,
}


def _patch_jsonc(text: str, settings: dict) -> tuple[str, list[str]]:
    """Insert keys into JSON-with-comments without disturbing the existing text.

    VS Code's settings.json is JSONC, so re-serialising it would destroy comments
    and formatting. A textual insertion after the opening brace keeps the file
    intact and stays valid JSONC.
    """
    added: list[str] = []
    missing = {key: value for key, value in settings.items() if f'"{key}"' not in text}
    if not missing:
        return text, added

    payload = "".join(
        f'\n    {json.dumps(key)}: {json.dumps(value)},' for key, value in missing.items()
    )
    brace = text.find("{")
    if brace == -1:
        return "{" + payload.rstrip(",") + "\n}\n", list(missing)
    patched = text[: brace + 1] + payload + text[brace + 1 :]
    added.extend(missing)
    return patched, added


def enable_autosave() -> list[str]:
    """Turn on per-second auto-save in any editor that is installed."""
    report: list[str] = []
    if sys.platform != "win32":
        return ["auto-save settings are only applied on Windows"]

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    for path in VSCODE_SETTINGS:
        if not path.parent.exists():
            continue
        existed = path.exists()
        original = path.read_text(encoding="utf-8-sig", errors="replace") if existed else ""
        patched, added = _patch_jsonc(original, AUTOSAVE_KEYS)
        if not added:
            report.append(f"{path}: already set")
            continue
        if existed:
            backup = path.with_name(f"{path.name}.upsguard-{stamp}.bak")
            shutil.copy2(path, backup)
            report.append(f"{path}: patched (backup {backup.name})")
        else:
            report.append(f"{path}: created")
        path.write_text(patched, encoding="utf-8")
    if not report:
        report.append("no supported editor settings found")
    return report
