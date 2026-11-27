"""Filesystem layout for UPSGuard.

Two different roots matter:

* RESOURCE_DIR - code and bundled assets (notify.ps1, the default config).
  When frozen by PyInstaller this is the temporary _MEIPASS directory.
* DATA_DIR - user data (config, logs, runtime state). Program Files is not
  writable, so an installed copy keeps its data in %LOCALAPPDATA%\\UPSGuard.
  A development checkout keeps everything beside the sources instead.
"""

from __future__ import annotations

import hashlib
import os
import sys
from pathlib import Path

APP_NAME = "UPSGuard"
# Shown in the startup message, /status and /last, so it is obvious which build
# is running. Keep in step with installer.iss.
APP_VERSION = "1.2.3"


def resource_dir() -> Path:
    bundled = getattr(sys, "_MEIPASS", None)
    if bundled:
        return Path(bundled)
    return Path(__file__).resolve().parent


def install_dir() -> Path:
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    return resource_dir()


def data_dir() -> Path:
    override = os.environ.get("UPSGUARD_DATA")
    if override:
        return Path(override).expanduser().resolve()
    if getattr(sys, "frozen", False):
        base = os.environ.get("LOCALAPPDATA") or str(Path.home())
        return Path(base) / APP_NAME
    return resource_dir()


RESOURCE_DIR = resource_dir()
INSTALL_DIR = install_dir()
DATA_DIR = data_dir()

CONFIG_FILE = DATA_DIR / "config.json"
LOG_DIR = DATA_DIR / "logs"
LOG_FILE = LOG_DIR / "upsguard.log"
RUNTIME_DIR = DATA_DIR / "runtime"
STATE_FILE = RUNTIME_DIR / "state.json"
CANCEL_FILE = RUNTIME_DIR / "cancel.request"
PAUSED_FILE = RUNTIME_DIR / "monitoring.paused"
# Present = alert on an outage but never power the PC off ("timer off").
TIMER_OFF_FILE = RUNTIME_DIR / "timer.off"
# Present = a separate settings window saved config.json; reload it when seen.
RELOAD_FILE = RUNTIME_DIR / "reload.request"
# Present = a second launch asked the running copy to show its settings window.
SHOW_FILE = RUNTIME_DIR / "show.request"
# Phone alerts are muted until the timestamp inside (see quiet.py).
QUIET_FILE = RUNTIME_DIR / "quiet.json"
# Present = the user chose Exit in the tray, so the watchdog must not restart
# the app. Cleared on the next real start.
EXIT_FILE = RUNTIME_DIR / "exit.requested"
# Present while the boot-time monitor (running as SYSTEM before anyone signs in)
# owns the watcher. The tray app stops it and takes over at sign-in.
HEADLESS_FILE = RUNTIME_DIR / "boot-monitor.json"
# Present while the signed-in tray app owns the watcher.
UI_FILE = RUNTIME_DIR / "tray-app.json"
# Written by the tray app: "I am signing in, stop the boot monitor and hand over".
TAKEOVER_FILE = RUNTIME_DIR / "takeover.request"
# Last version that announced itself. A different value means "show the
# release notes in the next startup Telegram message".
VERSION_FILE = RUNTIME_DIR / "last-version.txt"


def single_instance_name() -> str:
    """Named mutex shared by the running app and the watchdog's liveness check.

    Scoped to the data directory, so a development checkout and the installed
    app keep separate state and cannot block each other.
    """
    suffix = hashlib.sha1(str(DATA_DIR).encode("utf-8")).hexdigest()[:12]
    return f"Local\\UPSGuard.{suffix}"


def ensure_dirs() -> None:
    """Create the data directory and seed a default config on first run."""
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    LOG_DIR.mkdir(parents=True, exist_ok=True)
    RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
    if CONFIG_FILE.exists():
        return
    seed = RESOURCE_DIR / "config.json"
    if seed.exists() and seed.resolve() != CONFIG_FILE.resolve():
        CONFIG_FILE.write_text(seed.read_text(encoding="utf-8"), encoding="utf-8")
