"""Tests for the watchdog script: it must restart a dead app, but never a
deliberately closed one.

The script supports -DryRun, so every branch is exercised without starting or
killing anything real.

    python tools/test_watchdog.py
"""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-watchdog-"))
ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "watchdog.ps1"
failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


def run(data_dir: Path, with_exe: bool, process: str = "NoSuchProcess-xyz") -> str:
    """Copy the script into its own folder and run it in dry-run mode."""
    work = Path(tempfile.mkdtemp(prefix="upsguard-wd-run-", dir=SANDBOX))
    shutil.copy2(SCRIPT, work / "watchdog.ps1")
    if with_exe:
        (work / "UPSGuard.exe").write_bytes(b"stub")
    env = dict(os.environ)
    env["LOCALAPPDATA"] = str(data_dir)
    result = subprocess.run(
        [
            "powershell.exe",
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            str(work / "watchdog.ps1"),
            "-DryRun",
            "-ProcessName",
            process,
        ],
        capture_output=True,
        text=True,
        timeout=60,
        env=env,
    )
    return (result.stdout or "").strip()


print("watchdog decisions")
data = Path(tempfile.mkdtemp(prefix="upsguard-wd-data-", dir=SANDBOX))

check("missing exe does nothing", run(data, with_exe=False), "skip=no-exe")
check("a dead app is restarted", run(data, with_exe=True), "would-start")

# The user chose Exit: the watchdog must leave it alone. The script looks in
# %LOCALAPPDATA%\UPSGuard\runtime, so the flag goes there, not at the top.
runtime = data / "UPSGuard" / "runtime"
runtime.mkdir(parents=True, exist_ok=True)
(runtime / "exit.requested").write_text("2026-11-15T20:00:00", encoding="utf-8")
check(
    "a deliberate exit is respected",
    run(data, with_exe=True),
    "skip=exit-requested",
)

# Once the app starts again the flag is cleared, so the watchdog resumes.
(runtime / "exit.requested").unlink()
check("restarts again once the flag is cleared", run(data, with_exe=True), "would-start")

# A running app is left alone (powershell.exe is certainly running here).
check(
    "a running app is left alone",
    run(data, with_exe=True, process="powershell"),
    "skip=running",
)

print("\nscript contract")
text = SCRIPT.read_text(encoding="utf-8")
check(
    "it starts the tray app, not the settings window",
    '-ArgumentList "--tray"' in text,
)
check("it writes its own log", "watchdog.log" in text)
check("it does not need elevation", "RunLevel" not in text and "Highest" not in text)

# --------------------------------------------------------------------------- #
# The installed watchdog: UPSGuard.exe --watchdog, no console, no PowerShell.
# --------------------------------------------------------------------------- #
sys.path.insert(0, str(ROOT))
import paths  # noqa: E402
import watchdog  # noqa: E402
import actions  # noqa: E402

print("\nnative watchdog policy (no side effects)")
check("a dead app is restarted", watchdog.decide(False, False, True), "start")
check("a running app is left alone", watchdog.decide(False, True, True), "skip=running")
check(
    "a deliberate exit is respected",
    watchdog.decide(True, False, True),
    "skip=exit-requested",
)
check("a missing exe does nothing", watchdog.decide(False, False, False), "skip=no-exe")

print("\nnative watchdog wiring")
mode = watchdog.__doc__ or ""
check("mode is documented as windowless", "console window" in mode)

app_text = (ROOT / "app.py").read_text(encoding="utf-8")
check("app.py dispatches --watchdog", 'WATCHDOG_FLAGS = {"--watchdog"}' in app_text)
check(
    "dispatch happens before any console attach",
    app_text.index("watchdog.run()") < app_text.rindex("attach_console()"),
)

watchdog_text = (ROOT / "watchdog.py").read_text(encoding="utf-8")
check("it starts the tray app", '"--tray"' in watchdog_text)
check("it detaches, so no console appears", "DETACHED_PROCESS" in watchdog_text)
check(
    "it uses the same mutex as the app",
    "paths.single_instance_name()" in watchdog_text
    and "paths.single_instance_name()" in (ROOT / "upsguard.py").read_text(encoding="utf-8"),
)

print("\nthe installed task uses the exe, not PowerShell")
sandbox = Path(tempfile.mkdtemp(prefix="upsguard-wd-entry-", dir=SANDBOX))
installed = sandbox / "installed"
installed.mkdir()
(installed / "UPSGuard.exe").write_bytes(b"stub")
(installed / "watchdog.ps1").write_text("# stub", encoding="utf-8")
original_install = paths.INSTALL_DIR
try:
    paths.INSTALL_DIR = installed
    entry = actions.watchdog_entry()
finally:
    paths.INSTALL_DIR = original_install
check("the exe is preferred", entry is not None and "--watchdog" in entry)
check("no powershell in the installed entry", "powershell" not in (entry or "").lower())
check("the exe is quoted", '"' in (entry or ""))

print("\nliveness check uses a real mutex")
running_before = watchdog.instance_running()
check("nothing is running in this sandbox", running_before, False)

if sys.platform == "win32":
    import ctypes

    kernel32 = ctypes.windll.kernel32
    handle = kernel32.CreateMutexW(None, False, paths.single_instance_name())
    check("a held mutex reads as running", watchdog.instance_running(), True)
    kernel32.CloseHandle(handle)
    check("released mutex reads as stopped", watchdog.instance_running(), False)

print()
if failures:
    print(f"{len(failures)} watchdog test(s) failed")
    raise SystemExit(1)
print("all watchdog tests passed")
