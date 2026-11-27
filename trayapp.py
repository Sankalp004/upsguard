"""System tray front-end for UPSGuard.

One process owns both the tray icon and the monitor thread, so the user can:
  * see live status (online / power lost / paused)
  * enable or disable watching without uninstalling anything
  * cancel a pending shutdown
  * toggle "start with Windows"

Everything the tray does is also available from the command line, which is what
the installed shortcuts and the Run key use.
"""

from __future__ import annotations

import logging
import os
import subprocess
import sys
import threading
import time
import winsound
from datetime import datetime
from pathlib import Path

import pystray
from PIL import Image, ImageDraw

import actions
import autostart
import bootmode
import paths
import quiet
import upsguard

log = logging.getLogger("upsguard")

COLORS = {
    "online": (46, 158, 79),
    "warning": (217, 140, 0),
    "shutdown": (198, 40, 40),
    "paused": (122, 122, 122),
    "starting": (122, 122, 122),
}


def make_icon(severity: str) -> Image.Image:
    """A coloured disc with a lightning bolt - readable at 16x16."""
    size = 64
    image = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)
    colour = COLORS.get(severity, COLORS["starting"])
    draw.ellipse((2, 2, size - 2, size - 2), fill=colour, outline=(255, 255, 255, 210), width=3)
    bolt = [(36, 12), (20, 35), (30, 35), (26, 52), (44, 28), (33, 28)]
    draw.polygon(bolt, fill=(255, 255, 255, 240))
    return image


def _beep(seconds: int) -> None:
    if seconds <= 0:
        return
    end = time.time() + seconds
    while time.time() < end:
        try:
            winsound.Beep(880, 240)
            time.sleep(0.12)
            winsound.Beep(660, 240)
        except RuntimeError:
            return
        time.sleep(0.25)


class TrayApp:
    def __init__(
        self, config: dict, open_ui: bool = False, suppress_startup: bool = False
    ) -> None:
        self.config = config
        self.open_ui = open_ui
        self.monitor = upsguard.Monitor(config)
        self.monitor.suppress_startup = suppress_startup
        self.icon = pystray.Icon(
            "UPSGuard",
            icon=make_icon("starting"),
            title="UPSGuard - starting",
            menu=self._build_menu(),
        )
        self._last_severity = ""
        self._refresh_stop = threading.Event()

    # -- menu --------------------------------------------------------------- #

    def _build_menu(self) -> pystray.Menu:
        return pystray.Menu(
            pystray.MenuItem(lambda item: self.monitor.status_text(), None, enabled=False),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem(
                "Watch for power loss",
                self._toggle_monitoring,
                checked=lambda item: not self.monitor.paused,
            ),
            pystray.MenuItem(
                "Auto-shutdown timer",
                self._toggle_timer,
                checked=lambda item: self.monitor.timer_enabled,
            ),
            pystray.MenuItem(
                "Full-screen alert",
                self._toggle_overlay,
                checked=lambda item: self.monitor.overlay_enabled,
            ),
            pystray.MenuItem(
                "Alarm DND (this PC)",
                pystray.Menu(
                    pystray.MenuItem(
                        "Quiet hours schedule",
                        self._toggle_dnd,
                        checked=lambda item: bool(self.monitor.dnd.get("enabled")),
                    ),
                    pystray.Menu.SEPARATOR,
                    pystray.MenuItem("Silence for 30 min", self._mute_alarm(30)),
                    pystray.MenuItem("Silence for 1 hour", self._mute_alarm(60)),
                    pystray.MenuItem("Silence for 4 hours", self._mute_alarm(240)),
                    pystray.MenuItem(
                        "Silence until I turn it back on", self._mute_alarm(0)
                    ),
                    pystray.MenuItem(
                        "Silence completely (no toast)",
                        self._mute_alarm(0, quiet.MODE_ALL),
                    ),
                    pystray.Menu.SEPARATOR,
                    pystray.MenuItem("Alarm back on", self._unmute_alarm),
                ),
            ),
            pystray.MenuItem(
                "Shutdown after",
                pystray.Menu(
                    *[
                        pystray.MenuItem(
                            f"{minutes} min",
                            self._set_delay(minutes),
                            checked=lambda item, m=minutes: self.monitor.delay == m * 60,
                            radio=True,
                        )
                        for minutes in (2, 5, 10, 15, 30, 60)
                    ]
                ),
            ),
            pystray.MenuItem(
                "Cancel pending shutdown",
                self._cancel_pending,
                enabled=lambda item: self.monitor.state
                in (upsguard.STATE_COUNTDOWN, upsguard.STATE_ALERT),
            ),
            pystray.MenuItem("Check plug now", self._check_now),
            pystray.MenuItem("Send test message to phone", self._test_notification),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Settings...", self._open_settings, default=True),
            pystray.MenuItem("Live log", self._open_log),
            pystray.MenuItem("Open log folder", self._open_log_folder),
            pystray.MenuItem("Open config file", self._open_config_file),
            pystray.MenuItem(
                "Stream repair task (admin)",
                self._repair_task_toggle,
                checked=lambda item: actions.task_state(actions.REPAIR_TASK),
                visible=lambda item: actions.elevated_setup_available(),
            ),
            pystray.MenuItem(
                "Admin autostart, silent (admin)",
                self._admin_autostart_toggle,
                checked=lambda item: actions.task_state(actions.AUTOSTART_TASK),
                visible=lambda item: actions.elevated_setup_available(),
            ),
            pystray.MenuItem(
                "Watch before sign-in (boot monitor, admin)",
                self._boot_toggle,
                checked=lambda item: actions.task_state(actions.BOOT_TASK),
                visible=lambda item: actions.elevated_setup_available(),
            ),
            pystray.MenuItem(
                "Restart if it stops (5 min check)",
                self._watchdog_toggle,
                checked=lambda item: actions.task_state(actions.WATCHDOG_TASK),
                visible=lambda item: actions.watchdog_available(),
            ),
            pystray.MenuItem(
                "Restart as administrator",
                self._restart_elevated,
            ),
            pystray.MenuItem(
                "Start with Windows",
                self._toggle_autostart,
                checked=lambda item: autostart.is_enabled(),
            ),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Exit", self._quit),
        )

    # -- actions ------------------------------------------------------------ #

    def _toggle_monitoring(self, icon, item) -> None:
        if self.monitor.paused:
            self.monitor.resume()
            self.icon.notify("Watching the plug again.", "UPSGuard enabled")
        else:
            self.monitor.pause()
            self.icon.notify(
                "Monitoring stopped. No automatic shutdown will happen.",
                "UPSGuard disabled",
            )
        self._refresh()

    def _toggle_timer(self, icon, item) -> None:
        self.monitor.set_timer(not self.monitor.timer_enabled)
        self.icon.notify(
            "Outages will now power the PC down."
            if self.monitor.timer_enabled
            else "Timer off: outages will only alert. The PC stays on.",
            "Auto-shutdown timer",
        )
        self._refresh()

    def _toggle_overlay(self, icon, item) -> None:
        self.monitor.set_overlay(not self.monitor.overlay_enabled)
        self.icon.notify(
            "Full-screen warning is on again."
            if self.monitor.overlay_enabled
            else "Screen alerts off. Telegram alerts keep working.",
            "Full-screen alert",
        )
        self._refresh()

    def _toggle_dnd(self, icon, item) -> None:
        enabled = not bool(self.monitor.dnd.get("enabled"))
        self.icon.notify(self.monitor.set_dnd_schedule(enabled), "Alarm DND")
        self._refresh()

    def _mute_alarm(self, minutes: int, mode: str = quiet.MODE_SILENT):
        def handler(icon, item) -> None:
            self.icon.notify(self.monitor.mute_alarm(minutes, mode), "Alarm DND")
            self._refresh()

        return handler

    def _unmute_alarm(self, icon, item) -> None:
        self.icon.notify(self.monitor.unmute_alarm(), "Alarm DND")
        self._refresh()

    def _set_delay(self, minutes: int):
        def handler(icon, item) -> None:
            self.monitor.set_delay(minutes * 60)
            self.icon.notify(
                f"After an outage the PC waits {minutes} min before shutting down.",
                "Shutdown delay",
            )
            self._refresh()

        return handler

    def _cancel_pending(self, icon, item) -> None:
        paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
        upsguard.CANCEL_FILE.write_text("tray", encoding="utf-8")
        actions.cancel_pending_shutdown()
        self.monitor.cancel("cancelled from the tray")
        self.icon.notify("Pending shutdown cancelled.", "UPSGuard")
        self._refresh()

    def _test_notification(self, icon, item) -> None:
        def run() -> None:
            self.icon.notify(self.monitor.send_test_notification(), "UPSGuard")

        threading.Thread(target=run, daemon=True, name="tray-test-notify").start()

    def _check_now(self, icon, item) -> None:
        def run() -> None:
            plug = self.monitor.plug
            hosts = [plug.get("host") or ""] + list(plug.get("extra_hosts") or [])
            hosts = [host for host in hosts if host]
            if not hosts:
                self.icon.notify(
                    "No plug configured. Set plug.host in settings.", "UPSGuard"
                )
                return
            group = upsguard.probe.probe_group(
                hosts=hosts,
                ports=plug["ports"],
                timeout=float(plug["timeout_seconds"]),
                ping_enabled=bool(plug["ping_enabled"]),
                expected_mac=plug.get("mac"),
                detailed=True,
                labels=plug.get("labels") or {},
                macs=plug.get("macs") or {},
            )
            self.icon.notify(f"{group.describe()}\n{group.elapsed_ms} ms", "Plug check")

        threading.Thread(target=run, daemon=True).start()

    def _open_log(self, icon, item) -> None:
        """Live, colour-coded log window - not a text editor."""
        import log_ui

        try:
            log_ui.open_logs(paths.LOG_FILE)
        except Exception as exc:  # noqa: BLE001
            log.exception("Could not open the log window")
            self.icon.notify(str(exc), "Could not open the log")

    def _open_log_folder(self, icon, item) -> None:
        try:
            paths.LOG_DIR.mkdir(parents=True, exist_ok=True)
            os.startfile(paths.LOG_DIR)  # noqa: S606 - intentional shell open
        except OSError as exc:
            self.icon.notify(str(exc), "Could not open the log folder")

    def _open_settings(self, icon, item) -> None:
        """Native settings window - no hand-editing JSON."""
        self._show_settings()

    def _show_settings(self) -> None:
        """Open the settings window, or focus the one that is already open."""
        import settings_ui

        try:
            settings_ui.open_settings(
                self.monitor.config,
                self.monitor,
                config_path=self.monitor.config_path,
            )
        except Exception as exc:  # noqa: BLE001 - the tray must survive anything
            log.exception("Could not open the settings window")
            try:
                self.icon.notify(str(exc), "Could not open settings")
            except Exception:  # noqa: BLE001 - icon may not exist yet
                pass

    def _open_config_file(self, icon, item) -> None:
        """Escape hatch: the raw JSON, for the few fields the UI does not cover."""
        target = paths.CONFIG_FILE
        try:
            if target.exists():
                os.startfile(target)  # noqa: S606 - intentional shell open
                self.icon.notify(
                    "Editing config.json by hand? Choose Exit and start UPSGuard again.",
                    "UPSGuard settings",
                )
        except OSError as exc:
            self.icon.notify(str(exc), "Could not open the config file")

    def _toggle_autostart(self, icon, item) -> None:
        try:
            if autostart.is_enabled():
                autostart.disable()
                self.icon.notify("UPSGuard will no longer start with Windows.", "UPSGuard")
            else:
                autostart.enable()
                self.icon.notify("UPSGuard will start with Windows.", "UPSGuard")
        except OSError as exc:
            self.icon.notify(str(exc), "Could not change startup setting")
        self.icon.update_menu()

    def _task_toggle(self, installed: bool, task_name: str, mode_on: str,
                     mode_off: str, title: str, what: str) -> None:
        mode = mode_off if installed else mode_on
        if actions.launch_elevated_setup(mode=mode):
            # The elevated helper runs after UAC, so show the intended state now
            # and re-read the real one a few seconds later.
            actions.remember_task_state(task_name, not installed)
            threading.Timer(8.0, actions.refresh_task_state).start()
            verb = "removed" if installed else "installed"
            self.icon.notify(
                f"Approve the UAC prompt - the {what} will be {verb}.",
                title,
            )
        else:
            self.icon.notify("Could not start - see the log for details.", title)
        self.icon.update_menu()

    def _repair_task_toggle(self, icon, item) -> None:
        self._task_toggle(
            actions.repair_task_installed(),
            actions.REPAIR_TASK,
            "install-streamfix", "remove-streamfix",
            "Stream repair task",
            "elevated stream-repair task",
        )

    def _admin_autostart_toggle(self, icon, item) -> None:
        self._task_toggle(
            actions.autostart_task_installed(),
            actions.AUTOSTART_TASK,
            "install-autostart", "remove-autostart",
            "Admin autostart",
            "silent elevated autostart",
        )

    def _boot_toggle(self, icon, item) -> None:
        self._task_toggle(
            actions.boot_task_installed(),
            actions.BOOT_TASK,
            "install-boot", "remove-boot",
            "Boot monitor",
            "pre-sign-in boot monitor",
        )

    def _watchdog_toggle(self, icon, item) -> None:
        """Install or remove the restart task. No UAC: it is a per-user task."""
        if actions.watchdog_task_installed():
            ok = actions.remove_watchdog_task()
            message = (
                "Watchdog removed - UPSGuard will no longer restart by itself."
                if ok
                else "Could not remove the watchdog. See the log."
            )
        else:
            ok = actions.install_watchdog_task()
            message = (
                "Watchdog installed - checks every 5 minutes and restarts "
                "UPSGuard if it has stopped."
                if ok
                else "Could not install the watchdog. See the log."
            )
        try:
            icon.notify(message, "Watchdog")
        except Exception:  # noqa: BLE001 - a toast must not break the toggle
            pass
        icon.update_menu()

    def _restart_elevated(self, icon, item) -> None:
        if not actions.relaunch_elevated():
            self.icon.notify("Could not queue the relaunch - see the log.", "Restart as admin")
            return
        self.icon.notify(
            "Approve the UAC prompt in a moment - UPSGuard will close and "
            "reopen with admin rights.",
            "Restart as administrator",
        )
        self._quit(icon, item)

    def _quit(self, icon, item) -> None:
        log.info("Tray exit requested")
        # Tell the watchdog this exit was deliberate, so it does not bring the
        # app straight back. The flag is cleared by the next real start.
        try:
            paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
            paths.EXIT_FILE.write_text(
                datetime.now().isoformat(timespec="seconds"), encoding="utf-8"
            )
        except OSError as exc:
            log.warning("Could not record the exit request: %s", exc)
        self.monitor.stop()
        self._refresh_stop.set()
        self.icon.stop()

    # -- notifications ------------------------------------------------------ #

    def _notify(self, title: str, message: str, beep_seconds: int, level: str) -> None:
        try:
            self.icon.notify(message, title)
        except Exception:  # noqa: BLE001 - never let a toast break monitoring
            log.warning("Tray notification failed")
        if beep_seconds:
            threading.Thread(target=_beep, args=(beep_seconds,), daemon=True).start()

    # -- lifecycle ---------------------------------------------------------- #

    def _refresh(self) -> None:
        severity = self.monitor.severity()
        self.icon.title = f"UPSGuard - {self.monitor.status_text()}"
        if severity != self._last_severity:
            self._last_severity = severity
            self.icon.icon = make_icon(severity)
        try:
            self.icon.update_menu()
        except Exception:  # noqa: BLE001 - menu may be closing
            pass

    def _refresh_loop(self) -> None:
        while not self._refresh_stop.is_set():
            try:
                self._refresh()
            except Exception:  # noqa: BLE001
                log.exception("Status refresh failed")
            # A second launch (Start menu, Windows Search, Explorer) asks the
            # running copy to surface its UI instead of sitting silently in the
            # tray. Checked here so it reacts within two seconds.
            if paths.SHOW_FILE.exists():
                try:
                    paths.SHOW_FILE.unlink()
                except OSError:
                    pass
                log.info("Another launch asked to show the settings window")
                self._show_settings()
            self._refresh_stop.wait(2.0)

    def run(self) -> int:
        actions.set_notifier(self._notify)

        def setup(icon: pystray.Icon) -> None:
            icon.visible = True
            self._refresh()
            if self.monitor.paused:
                icon.notify(
                    "Monitoring is paused. Right-click the tray icon to enable it.",
                    "UPSGuard",
                )
            elif not self.monitor.plug.get("host"):
                icon.notify(
                    "No plug configured yet. Open Settings to add your plug.",
                    "UPSGuard",
                )
            threading.Thread(target=self.monitor.run, daemon=True).start()
            threading.Thread(target=self._refresh_loop, daemon=True).start()
            if self.open_ui:
                # Launched from the Start menu / Windows Search: honour the
                # click by opening the real UI, not just dropping into the tray.
                threading.Timer(0.4, self._show_settings).start()

        self.icon.run(setup=setup)
        self.monitor.stop()
        return 0


def main(argv: list[str] | None = None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    paths.ensure_dirs()
    config = upsguard.load_config(paths.CONFIG_FILE)
    upsguard.setup_logging(config, echo=False)
    log.info("Tray app starting (pid %s)", os.getpid())
    # The menu shows task checkmarks; keep them cached so a rebuild never starts
    # schtasks.exe (see actions.start_task_state_refresher).
    actions.start_task_state_refresher()

    if not upsguard.acquire_single_instance():
        log.info("Already running - asking the existing instance to show its UI")
        try:
            paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
            paths.SHOW_FILE.write_text(datetime.now().isoformat(timespec="seconds"), encoding="utf-8")
        except OSError as exc:
            log.warning("Could not request the settings window: %s", exc)
        return 3

    # The boot monitor (if any) owns the watcher until we ask it to stop. Never
    # start a second poller: two instances would fight over the state file and
    # could both schedule a shutdown.
    was_headless = bootmode.headless_pid() is not None
    bootmode.write_pid(paths.UI_FILE)
    if not bootmode.request_takeover():
        log.error(
            "The boot monitor did not stop within the takeover timeout - "
            "leaving it in charge instead of starting a second watcher"
        )
        bootmode.remove_own(paths.UI_FILE)
        return 4
    log.info("Tray app owns the watcher%s", " (took over from the boot monitor)" if was_headless else "")

    # A real start cancels a previous tray "Exit": from here on the watchdog is
    # allowed to restart this app if it disappears.
    try:
        paths.EXIT_FILE.unlink(missing_ok=True)
    except OSError:
        pass

    try:
        # No flags means a deliberate launch (Start menu, Windows Search, double
        # click): show the settings window. The autostart entry passes --tray so
        # a login stays quiet in the notification area.
        return TrayApp(
            config, open_ui=not argv, suppress_startup=was_headless
        ).run()
    finally:
        bootmode.remove_own(paths.UI_FILE)


if __name__ == "__main__":
    sys.exit(main())
