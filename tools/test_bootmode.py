"""Tests for the pre-sign-in monitor and its install/uninstall contract.

    python tools/test_bootmode.py
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-boot-"))
os.environ["UPSGUARD_DATA"] = str(SANDBOX)
sys.path.insert(0, str(ROOT))

import app  # noqa: E402
import bootmode  # noqa: E402
import paths  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


def restore(name: str, value) -> None:
    setattr(bootmode, name, value)


print("pid files survive only for the boot that wrote them")
own = bootmode.write_pid.__doc__ is not None
check("write_pid is documented", own)
paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
record = paths.RUNTIME_DIR / "probe.json"
bootmode.write_pid(record)
check("our own pid is alive", bootmode.pid_alive(os.getpid()))
check("an unused pid is not alive", bootmode.pid_alive(999_999), False)
# Regression: os.kill(pid, 0) raises WinError 87 on Windows, which used to make
# every live same-user process look dead.
child = subprocess.Popen(
    [sys.executable, "-c", "import time; time.sleep(30)"],
    stdout=subprocess.DEVNULL,
    stderr=subprocess.DEVNULL,
    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
)
try:
    time.sleep(0.3)
    check("a live same-user process is alive", bootmode.pid_alive(child.pid))
finally:
    child.terminate()
    try:
        child.wait(timeout=5)
    except subprocess.TimeoutExpired:
        child.kill()
        child.wait()
check("a finished process is not alive", bootmode.pid_alive(child.pid), False)
check("the owner is us", bootmode.owner_pid(record), os.getpid())

original_boot_time = bootmode.boot_time
original_known = bootmode._boot_known
original_cached = bootmode._boot_time
try:
    bootmode._boot_known = True
    bootmode._boot_time = time.time() + 3600
    check("a file from an earlier boot is stale", bootmode.owner_pid(record), None)
    check("the stale file is removed", record.exists(), False)
finally:
    bootmode._boot_known = original_known
    bootmode._boot_time = original_cached
    bootmode.boot_time = original_boot_time

bootmode.write_pid(record)
other = paths.RUNTIME_DIR / "other.json"
other.write_text(json.dumps({"pid": 999_999}), encoding="utf-8")
bootmode.remove_own(other)
check("remove_own leaves somebody else's file alone", other.exists())
bootmode.remove_own(record)
check("remove_own removes our file", record.exists(), False)
other.unlink()

print("\nexit request is per Windows session")
original_exit = bootmode.exit_requested
try:
    check("no marker means no exit", bootmode.exit_requested(), False)
    paths.EXIT_FILE.write_text("now", encoding="utf-8")
    check("a marker from this boot counts", bootmode.exit_requested(), True)
    boot = bootmode.boot_time()
    if boot is not None:
        os.utime(paths.EXIT_FILE, (boot - 120, boot - 120))
        check("a marker from before boot is ignored", bootmode.exit_requested(), False)
        check("the stale marker is removed", paths.EXIT_FILE.exists(), False)
finally:
    bootmode.exit_requested = original_exit
    paths.EXIT_FILE.unlink(missing_ok=True)

print("\ntakeover requests")
paths.TAKEOVER_FILE.unlink(missing_ok=True)
check("no request yet", bootmode.takeover_requested(), False)
bootmode.write_pid(paths.TAKEOVER_FILE)
check("a live request is honoured", bootmode.takeover_requested(), True)
os.utime(paths.TAKEOVER_FILE, (time.time() - 3600, time.time() - 3600))
check("an old request is ignored", bootmode.takeover_requested(), False)
check("the old request is removed", paths.TAKEOVER_FILE.exists(), False)
paths.TAKEOVER_FILE.write_text(json.dumps({"pid": 999_999}), encoding="utf-8")
check("a request from a dead tray is ignored", bootmode.takeover_requested(), False)
paths.TAKEOVER_FILE.unlink(missing_ok=True)

print("\nboot-check policy")
original_ui = bootmode.ui_pid
original_headless = bootmode.headless_pid
original_exit = bootmode.exit_requested
try:
    bootmode.ui_pid = lambda: 10
    check("tray running -> do nothing", bootmode.should_start_headless(), (False, "ui"))
    bootmode.ui_pid = lambda: None
    bootmode.headless_pid = lambda: 11
    check("monitor running -> do nothing", bootmode.should_start_headless(), (False, "headless"))
    bootmode.headless_pid = lambda: None
    bootmode.exit_requested = lambda: True
    check("deliberate exit -> do nothing", bootmode.should_start_headless(), (False, "exit"))
    bootmode.exit_requested = lambda: False
    check("nothing owns it -> start", bootmode.should_start_headless(), (True, "start"))
finally:
    bootmode.ui_pid = original_ui
    bootmode.headless_pid = original_headless
    bootmode.exit_requested = original_exit

print("\nheadless launch is detached and windowless")
import subprocess  # noqa: E402

captured = {}


class FakePopen:
    def __init__(self, command, **kwargs):
        captured["command"] = command
        captured["kwargs"] = kwargs


original_popen = subprocess.Popen
try:
    subprocess.Popen = FakePopen
    check("start_headless reports success", bootmode.start_headless(), True)
finally:
    subprocess.Popen = original_popen
check("it starts --boot", "--boot" in captured["command"])
check("it names the user's data folder", "--data" in captured["command"])
check(
    "it is detached",
    bool(
        captured["kwargs"].get("creationflags", 0)
        & (bootmode.DETACHED_PROCESS | bootmode.CREATE_NO_WINDOW)
    ),
)
check("boot.log records the start", (paths.LOG_DIR / "boot.log").exists())

print("\ntakeover waits for the headless monitor to leave")
original_headless = bootmode.headless_pid
try:
    bootmode.headless_pid = lambda: None
    check("no monitor -> immediate takeover", bootmode.request_takeover(0.2), True)
    calls = {"n": 0}

    def leaving():
        calls["n"] += 1
        return os.getpid() if calls["n"] == 1 else None

    bootmode.headless_pid = leaving
    check("monitor leaves -> takeover", bootmode.request_takeover(2.0), True)
    bootmode.headless_pid = lambda: os.getpid()
    check("monitor stays -> no takeover", bootmode.request_takeover(0.4), False)
    check("the request is cleaned up", paths.TAKEOVER_FILE.exists(), False)
finally:
    bootmode.headless_pid = original_headless

print("\n--data is applied before paths is imported")
old = os.environ.get("UPSGUARD_DATA")
try:
    os.environ.pop("UPSGUARD_DATA", None)
    rest = app._split_data_arg(["--boot-check", "--data", r"C:\Some Folder\UPSGuard"])
    check("the flag is removed", rest, ["--boot-check"])
    check("the env is set", os.environ.get("UPSGUARD_DATA"), r"C:\Some Folder\UPSGuard")
    rest = app._split_data_arg([r"--data=C:\X", "--tray"])
    check("--data=... also works", rest, ["--tray"])
finally:
    if old is None:
        os.environ.pop("UPSGUARD_DATA", None)
    else:
        os.environ["UPSGUARD_DATA"] = old

print("\nwiring and uninstall contract")
app_text = (ROOT / "app.py").read_text(encoding="utf-8")
check("app dispatches --boot-check", 'BOOT_CHECK_FLAGS = {"--boot-check"}' in app_text)
check("app dispatches --boot", 'BOOT_FLAGS = {"--boot"}' in app_text)
check(
    "boot dispatch happens before the console attach",
    app_text.index("bootapp.run_boot()") < app_text.rindex("attach_console()"),
)

tray_text = (ROOT / "trayapp.py").read_text(encoding="utf-8")
check("tray writes its ownership file", "write_pid(paths.UI_FILE)" in tray_text)
check("tray asks for a takeover", "request_takeover()" in tray_text)
check("tray removes its ownership file", "remove_own(paths.UI_FILE)" in tray_text)
check("tray suppresses the duplicate startup alert", "suppress_startup=was_headless" in tray_text)

setup_text = (ROOT / "elevated-setup.ps1").read_text(encoding="utf-8")
for mode in ("install-boot", "remove-boot", "remove-all", "install-all"):
    check(f"setup supports {mode}", mode in setup_text)
check("the boot task is a SYSTEM task", '"SYSTEM"' in setup_text and "ServiceAccount" in setup_text)
check("it runs --boot-check", "--boot-check" in setup_text)
check("it repeats every five minutes", "Minutes 5" in setup_text)
check("it passes the data folder", "-DataDir" in setup_text and '--data `"' in setup_text)
check("remove-all removes every task", "Remove-Boot" in setup_text and "Remove-Watchdog" in setup_text)
check("remove-all removes the Run key", "RunKey=removed" in setup_text)
check("cleanup self-elevates when needed", "RunAs" in setup_text and "NoElevate" in setup_text)
check("task registration fails loudly", "Register-ScheduledTask" in setup_text and "-ErrorAction Stop" in setup_text)
check(
    "a SYSTEM task is verified by the elevated child, not a normal token",
    "cannot even read" in setup_text and "no result from elevated child" in setup_text,
)
check("removal verifies the task is gone", "DelBoot=failed: still registered" in setup_text)
check(
    "installing or removing clears a leftover SYSTEM monitor",
    "Stop-SessionZeroMonitors" in setup_text,
)
check("the child exits nonzero on failure", '-match "=failed"' in setup_text and "exit 1" in setup_text)
check("watchdog.ps1 is not deleted as dead code", (ROOT / "watchdog.ps1").exists())
check("the legacy install-task.ps1 is gone", not (ROOT / "install-task.ps1").exists())
check("a cleanup verifier exists", (ROOT / "tools" / "verify_cleanup.ps1").exists())

iss_text = (ROOT / "installer.iss").read_text(encoding="utf-8")
check(
    "installer version matches the app",
    f'#define AppVersion "{paths.APP_VERSION}"' in iss_text,
)
check("installer offers the boot monitor", 'Name: "bootmonitor"' in iss_text)
check("installer installs the boot task", "-Mode install-boot" in iss_text)
check("uninstall runs remove-all", "-Mode remove-all" in iss_text)
check("uninstall removes the data folder", '{localappdata}\\UPSGuard' in iss_text)
check("uninstall removes helper result files", "elevated-setup-result.txt" in iss_text)
check("uninstall checks for leftover tasks", "UPSGuard-Boot" in iss_text and "usPostUninstall" in iss_text)
check("install stops the running app first", "PrepareToInstall" in iss_text and "/IM {#AppExe} /F" in iss_text)
check("install pauses and resumes the watchdog", "/DISABLE" in iss_text and "/ENABLE" in iss_text)
check(
    "install does not let Restart Manager abort the upgrade",
    "CloseApplications=no" in iss_text,
)
check("the tray starts as the original user", "runasoriginaluser" in iss_text)
check(
    "install clears the deliberate-stop marker",
    "last-exit.json" in iss_text and "DeleteFile" in iss_text,
)
check(
    "install pauses the boot task and resumes it after [Run]",
    "/TN UPSGuard-Boot /DISABLE" in iss_text and "CurStep = ssDone" in iss_text,
)
session_text = (ROOT / "session_end.py").read_text(encoding="utf-8")
check("an installer close request is not a shutdown", "ENDSESSION_CLOSEAPP" in session_text)

readme = (ROOT / "README.md").read_text(encoding="utf-8")
check("README tracks what the installer changes", "What the installer changes" in readme)

print("\nupdate changelog")
import changelog  # noqa: E402

check(
    f"{paths.APP_VERSION} has release notes",
    bool(changelog.notes(paths.APP_VERSION)),
)
check(
    "the notes are plain text",
    changelog.text(paths.APP_VERSION).startswith("- "),
)
check("an unknown version has no notes", changelog.text("0.0.0"), "")
upsguard_text = (ROOT / "upsguard.py").read_text(encoding="utf-8")
check("the startup alert includes the notes", "What's new in" in upsguard_text)
check("the version is remembered", "VERSION_FILE" in (ROOT / "paths.py").read_text(encoding="utf-8"))
check("remove-all clears the version marker", "last-version.txt" in setup_text)

print()
if failures:
    print(f"{len(failures)} boot-mode test(s) failed")
    raise SystemExit(1)
print("all boot-mode tests passed")
