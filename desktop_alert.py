"""Full-screen, always-on-top alert window.

This is the notification that actually matters when the PC is being driven
remotely: the user is looking at the screen (through Sunshine/Moonlight), so the
warning has to be impossible to miss, above whatever is running, with a live
countdown and a Cancel button.

Tkinter is used on purpose - it ships with CPython and PyInstaller bundles it,
so the alert works in the frozen exe with no extra runtime.
"""

from __future__ import annotations

import logging
import threading
import time

log = logging.getLogger("upsguard")

_lock = threading.Lock()
_thread: threading.Thread | None = None
_stop: threading.Event | None = None
# The boot-time monitor runs in session 0, where there is no desktop to draw on.
# It turns this off so a Tk thread is never even started there.
_enabled = True


def set_enabled(enabled: bool) -> None:
    """Allow or suppress the overlay (the boot monitor suppresses it)."""
    global _enabled
    _enabled = bool(enabled)


def enabled() -> bool:
    return _enabled


def show(
    deadline: float,
    title: str = "MAINS POWER LOST",
    message: str = "This PC is running on UPS battery.",
    on_cancel=None,
    accent: str = "#b91c1c",
    countdown: bool = True,
) -> None:
    """Display the overlay until `hide()` is called (or the user dismisses it).

    `countdown=False` is used when the auto-shutdown timer is off: the warning
    still has to be unmissable, but there is no deadline to count down to.
    """
    global _thread, _stop

    hide()
    if not _enabled:
        return
    stop = threading.Event()
    thread = threading.Thread(
        target=_run,
        args=(deadline, title, message, on_cancel, accent, stop, countdown),
        daemon=True,
        name="alert-overlay",
    )
    with _lock:
        _thread, _stop = thread, stop
    thread.start()


def hide(timeout: float = 2.0) -> None:
    """Close the overlay, if one is open. Safe to call from any thread."""
    global _thread, _stop

    with _lock:
        thread, stop = _thread, _stop
        _thread, _stop = None, None

    if stop is not None:
        stop.set()
    if thread and thread.is_alive() and thread is not threading.current_thread():
        thread.join(timeout)


def is_visible() -> bool:
    thread = _thread
    return bool(thread and thread.is_alive())


def _run(
    deadline: float,
    title: str,
    message: str,
    on_cancel,
    accent: str,
    stop: threading.Event,
    countdown: bool = True,
) -> None:
    try:
        import tkinter as tk
    except Exception as exc:  # noqa: BLE001 - tkinter may be stripped from a build
        log.error("Full-screen alert unavailable (no tkinter): %s", exc)
        return

    try:
        root = tk.Tk()
    except Exception as exc:  # noqa: BLE001
        log.error("Could not create the alert window: %s", exc)
        return

    root.title("UPSGuard - power lost")
    root.overrideredirect(True)
    root.attributes("-topmost", True)
    root.configure(bg="#1b0707")
    width = root.winfo_screenwidth()
    height = root.winfo_screenheight()
    root.geometry(f"{width}x{height}+0+0")

    container = tk.Frame(root, bg="#1b0707")
    container.place(relx=0.5, rely=0.5, anchor="center")

    tk.Label(
        container,
        text="POWER LOST",
        font=("Segoe UI", 64, "bold"),
        fg=accent,
        bg="#1b0707",
    ).pack(pady=(0, 6))

    tk.Label(
        container,
        text=title,
        font=("Segoe UI", 28, "bold"),
        fg="#ffffff",
        bg="#1b0707",
    ).pack(pady=(0, 18))

    tk.Label(
        container,
        text=message,
        font=("Segoe UI", 18),
        fg="#e5e7eb",
        bg="#1b0707",
        justify="center",
        wraplength=int(width * 0.7),
    ).pack(pady=(0, 28))

    countdown_label = tk.Label(
        container,
        text="--:--" if countdown else "TIMER OFF",
        font=("Consolas", 96, "bold"),
        fg="#fbbf24" if countdown else "#f59e0b",
        bg="#1b0707",
    )
    countdown_label.pack(pady=(0, 6))

    tk.Label(
        container,
        text=(
            "until shutdown  -  save your work now"
            if countdown
            else "auto-shutdown is disabled  -  save your work anyway"
        ),
        font=("Segoe UI", 16),
        fg="#9ca3af",
        bg="#1b0707",
    ).pack(pady=(0, 30))

    buttons = tk.Frame(container, bg="#1b0707")
    buttons.pack()

    def dismiss() -> None:
        log.info("Alert overlay dismissed by user (countdown continues)")
        stop.set()
        root.destroy()

    def cancel_shutdown() -> None:
        log.warning("User pressed Cancel in the alert overlay")
        if on_cancel is not None:
            try:
                on_cancel()
            except Exception:  # noqa: BLE001
                log.exception("Cancel callback failed")
        stop.set()
        root.destroy()

    cancel_button = tk.Button(
        buttons,
        text="CANCEL SHUTDOWN",
        font=("Segoe UI", 18, "bold"),
        bg="#b91c1c",
        fg="#ffffff",
        activebackground="#dc2626",
        activeforeground="#ffffff",
        relief="flat",
        padx=28,
        pady=14,
        cursor="hand2",
        command=cancel_shutdown,
    )
    cancel_button.pack(side="left", padx=12)

    tk.Button(
        buttons,
        text="HIDE (countdown continues)",
        font=("Segoe UI", 14),
        bg="#374151",
        fg="#e5e7eb",
        activebackground="#4b5563",
        activeforeground="#ffffff",
        relief="flat",
        padx=20,
        pady=14,
        cursor="hand2",
        command=dismiss,
    ).pack(side="left", padx=12)

    tk.Label(
        root,
        text="UPSGuard  -  this PC is on battery.  Files are auto-saved; "
        "the machine will power down cleanly.",
        font=("Segoe UI", 12),
        fg="#6b7280",
        bg="#1b0707",
    ).pack(side="bottom", pady=24)

    def tick() -> None:
        if stop.is_set():
            try:
                root.destroy()
            except Exception:  # noqa: BLE001
                pass
            return
        if not countdown:
            root.after(1000, tick)
            return
        remaining = int(max(0, deadline - time.time()))
        countdown_label.config(text=f"{remaining // 60}:{remaining % 60:02d}")
        root.after(250, tick)

    def keep_on_top() -> None:
        """Windows sometimes drops topmost when a fullscreen app changes mode."""
        if stop.is_set():
            return
        try:
            root.attributes("-topmost", True)
            root.lift()
        except Exception:  # noqa: BLE001
            pass
        root.after(2000, keep_on_top)

    def force_foreground() -> None:
        try:
            import ctypes

            hwnd = ctypes.windll.user32.GetParent(root.winfo_id()) or root.winfo_id()
            ctypes.windll.user32.SetWindowPos(
                hwnd, -1, 0, 0, width, height, 0x0040 | 0x0001
            )  # HWND_TOPMOST, SWP_SHOWWINDOW | SWP_NOSIZE
            ctypes.windll.user32.SetForegroundWindow(hwnd)
            ctypes.windll.user32.BringWindowToTop(hwnd)
        except Exception:  # noqa: BLE001
            pass

    root.after(50, force_foreground)
    root.after(300, tick)
    root.after(2000, keep_on_top)

    try:
        root.mainloop()
    except Exception:  # noqa: BLE001
        log.exception("Alert overlay crashed")
    finally:
        log.info("Alert overlay closed")
