"""Frozen-application entry point.

PyInstaller builds this into UPSGuard.exe. Running with no arguments (or
--tray) shows the tray icon; --watchdog is the silent self-restart check the
scheduled task runs; --boot-check / --boot are the pre-sign-in monitor; the
other flags behave like upsguard.py.

The exe is linked as a windowed app, so a CLI flag has no console of its own.
Attaching to the launching console keeps `UPSGuard.exe --check` usable from a
terminal instead of printing into the void.
"""

from __future__ import annotations

import os
import sys

TRAY_FLAGS = {"--tray", "--minimized"}
WATCHDOG_FLAGS = {"--watchdog"}
BOOT_CHECK_FLAGS = {"--boot-check"}
BOOT_FLAGS = {"--boot"}


def attach_console() -> None:
    """Borrow the parent console (if any) so print()/logging reach the user."""
    if sys.platform != "win32" or sys.stdout is not None:
        return
    try:
        import ctypes

        if not ctypes.windll.kernel32.AttachConsole(-1):  # ATTACH_PARENT_PROCESS
            return
        sys.stdout = open("CONOUT$", "w", encoding="utf-8", buffering=1)  # noqa: SIM115
        sys.stderr = open("CONOUT$", "w", encoding="utf-8", buffering=1)  # noqa: SIM115
    except OSError:
        pass


def _split_data_arg(argv: list[str]) -> list[str]:
    """Apply ``--data DIR`` before anything imports ``paths``.

    The boot task runs as SYSTEM, whose ``%LOCALAPPDATA%`` is not the user's, so
    it has to name the data folder explicitly. ``paths`` snapshots the value at
    import time, which is why this runs first and the flag is removed before
    the normal argument parser sees it.
    """
    rest: list[str] = []
    index = 0
    while index < len(argv):
        arg = argv[index]
        if arg == "--data" and index + 1 < len(argv):
            os.environ["UPSGUARD_DATA"] = argv[index + 1]
            index += 2
            continue
        if arg.startswith("--data="):
            os.environ["UPSGUARD_DATA"] = arg.split("=", 1)[1]
            index += 1
            continue
        rest.append(arg)
        index += 1
    return rest


def suppress_error_dialogs() -> None:
    """Keep failed helper processes from popping a modal dialog.

    UPSGuard starts short-lived console helpers (ping, schtasks, qwinsta...).
    During logon, shutdown or heavy load one can fail with
    STATUS_DLL_INIT_FAILED (0xc0000142) and Windows would show an
    "Application Error" box over whatever the user is doing. The caller already
    handles the failure, so silence the box. The mode is inherited by children.
    """
    if sys.platform != "win32":
        return
    try:
        import ctypes

        sem_failcriticalerrors = 0x0001
        sem_nogpfault_errorbox = 0x0002
        sem_noopenfileerrorbox = 0x8000
        mode = (
            sem_failcriticalerrors
            | sem_nogpfault_errorbox
            | sem_noopenfileerrorbox
        )
        kernel32 = ctypes.windll.kernel32
        kernel32.SetErrorMode(mode)
        kernel32.SetThreadErrorMode(mode, None)
    except Exception:  # noqa: BLE001 - cosmetic only, never block startup
        pass


def main() -> int:
    suppress_error_dialogs()
    argv = _split_data_arg(sys.argv[1:])
    if argv and argv[0] in WATCHDOG_FLAGS:
        # Called by the scheduled task. Deliberately before attach_console():
        # this mode must never open a window of any kind.
        import watchdog

        return watchdog.run()
    if argv and argv[0] in BOOT_CHECK_FLAGS:
        import bootapp

        return bootapp.run_check()
    if argv and argv[0] in BOOT_FLAGS:
        import bootapp

        return bootapp.run_boot()
    if not argv or argv[0] in TRAY_FLAGS:
        import trayapp

        return trayapp.main(argv)

    attach_console()
    import upsguard

    return upsguard.main(argv)


if __name__ == "__main__":
    sys.exit(main())
