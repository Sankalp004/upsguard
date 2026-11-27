"""Boot-time monitor: watch the plug before anyone signs in.

``UPSGuard.exe --boot-check`` is what the ``UPSGuard-Boot`` scheduled task runs
at startup and every five minutes. It is a short, windowless policy check: if
the tray app is not signed in and no boot monitor is alive, it spawns the
long-lived ``--boot`` process and exits.

``--boot`` is the actual watcher. It runs as SYSTEM in session 0, where there is
no user desktop, so the full-screen overlay and the local beep are disabled.
Everything that still makes sense works: polling the plug, Telegram alerts and
commands, countdowns, and the shutdown/restart/sleep actions.

When the user signs in, the tray app writes ``TAKEOVER_FILE``. This process sees
it, stops its monitor, removes its PID file, and exits; the tray then starts the
same ``Monitor`` with the overlay and sound available again.
"""

from __future__ import annotations

import logging
import os
import threading

import actions
import bootmode
import desktop_alert
import paths
import upsguard

log = logging.getLogger("upsguard")

TAKEOVER_POLL_SECONDS = 1.0


def _local_notifier(title: str, message: str, beep_seconds: int, level: str) -> None:
    """Session 0 has no toast host or sound device; keep the text in the log."""
    log.info("LOCAL [%s] %s: %s", level, title, message)


def run_check() -> int:
    """Scheduled-task entry point. Fast, quiet, safe to run every five minutes."""
    paths.ensure_dirs()
    start, reason = bootmode.should_start_headless()
    if not start:
        log.debug("Boot check: nothing to do (%s)", reason)
        return 0
    return 0 if bootmode.start_headless() else 1


def run_boot() -> int:
    """Long-lived headless watcher."""
    paths.ensure_dirs()
    config = upsguard.load_config(paths.CONFIG_FILE)
    upsguard.setup_logging(config, echo=False)
    log.info(
        "Boot monitor starting (pid %s, version %s)",
        os.getpid(),
        paths.APP_VERSION,
    )

    if not upsguard.acquire_single_instance():
        log.info("A boot monitor is already running - exiting")
        return 0

    # A real start clears a deliberate Exit. exit_requested() already ignores
    # markers from before this boot, so this only matters when the user exited
    # and the task was restarted by hand.
    try:
        paths.EXIT_FILE.unlink(missing_ok=True)
    except OSError:
        pass

    bootmode.write_pid(paths.HEADLESS_FILE)
    # Session 0: never create a Tk window or spawn a toast/sound process.
    desktop_alert.set_enabled(False)
    actions.set_notifier(_local_notifier)

    monitor = upsguard.Monitor(config)
    monitor.headless = True
    stop_watch = threading.Event()

    def watch_for_tray() -> None:
        while not stop_watch.wait(TAKEOVER_POLL_SECONDS):
            if bootmode.takeover_requested() or bootmode.ui_pid() is not None:
                log.info("Tray app is taking over - stopping the boot monitor")
                monitor.stop()
                return

    threading.Thread(
        target=watch_for_tray, daemon=True, name="boot-takeover"
    ).start()

    try:
        return monitor.run()
    finally:
        stop_watch.set()
        bootmode.clear_takeover()
        bootmode.remove_own(paths.HEADLESS_FILE)
        desktop_alert.hide()
        log.info("Boot monitor stopped")
