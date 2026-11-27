"""Live log viewer, in a real window instead of Notepad.

Used twice: as the "Logs" tab of the settings window and as the standalone
window opened by the tray ("Live log"). It tails `logs/upsguard.log`, colour
codes warnings and errors, and can filter by level without leaving the app.
"""

from __future__ import annotations

import logging
import os
import threading
import tkinter as tk
from collections import deque
from pathlib import Path
from tkinter import ttk

import paths

log = logging.getLogger("upsguard")

MAX_LINES = 5000
TAIL_BYTES = 512 * 1024
POLL_MS = 600

COLOURS = {
    "WARNING": "#b45309",
    "ERROR": "#b91c1c",
    "CRITICAL": "#b91c1c",
    "INFO": "#111827",
    "DEBUG": "#6b7280",
}


def _level_of(line: str) -> str:
    for level in ("CRITICAL", "ERROR", "WARNING", "INFO", "DEBUG"):
        if f" {level} " in line or f"\t{level}\t" in line:
            return level
    return "INFO"


class LogViewer(ttk.Frame):
    """A ttk frame that follows the log file until it is destroyed."""

    def __init__(self, master, log_path: Path | None = None, height: int = 22) -> None:
        super().__init__(master)
        self.path = Path(log_path) if log_path else paths.LOG_FILE
        self._lines: deque[str] = deque(maxlen=MAX_LINES)
        self._offset = 0
        self._pending = ""
        self._paused = False
        self._after_id = None
        self._level = tk.StringVar(value="All")
        self._follow = tk.BooleanVar(value=True)
        self._count = tk.StringVar(value="")

        toolbar = ttk.Frame(self)
        toolbar.pack(fill="x", pady=(0, 6))

        ttk.Label(toolbar, text="Show:").pack(side="left")
        level_box = ttk.Combobox(
            toolbar,
            textvariable=self._level,
            values=["All", "INFO", "WARNING", "ERROR"],
            state="readonly",
            width=9,
        )
        level_box.pack(side="left", padx=(4, 12))
        level_box.bind("<<ComboboxSelected>>", lambda _event: self._rerender())

        ttk.Checkbutton(
            toolbar, text="Follow", variable=self._follow, command=self._scroll_end
        ).pack(side="left")
        ttk.Button(toolbar, text="Pause", width=7, command=self._toggle_pause).pack(
            side="left", padx=(10, 0)
        )
        self._pause_button = toolbar.winfo_children()[-1]
        ttk.Button(toolbar, text="Clear view", width=9, command=self._clear).pack(
            side="left", padx=(6, 0)
        )
        ttk.Button(toolbar, text="Copy", width=6, command=self._copy).pack(
            side="left", padx=(6, 0)
        )
        ttk.Button(
            toolbar,
            text="Open folder",
            command=lambda: self._open_folder(),
        ).pack(side="right")

        body = ttk.Frame(self)
        body.pack(fill="both", expand=True)

        self.text = tk.Text(
            body,
            height=height,
            wrap="none",
            relief="flat",
            borderwidth=1,
            font=("Consolas", 9),
            background="#ffffff",
            foreground="#111827",
            state="disabled",
        )
        y_scroll = ttk.Scrollbar(body, orient="vertical", command=self.text.yview)
        x_scroll = ttk.Scrollbar(body, orient="horizontal", command=self.text.xview)
        self.text.configure(yscrollcommand=y_scroll.set, xscrollcommand=x_scroll.set)

        self.text.grid(row=0, column=0, sticky="nsew")
        y_scroll.grid(row=0, column=1, sticky="ns")
        x_scroll.grid(row=1, column=0, sticky="ew")
        body.rowconfigure(0, weight=1)
        body.columnconfigure(0, weight=1)

        for level, colour in COLOURS.items():
            self.text.tag_configure(level.lower(), foreground=colour)
        self.text.tag_configure("critical", foreground="#7f1d1d", background="#fee2e2")

        ttk.Label(self, textvariable=self._count, anchor="w").pack(
            fill="x", pady=(4, 0)
        )

        self.start()

    # -- lifecycle ---------------------------------------------------------- #

    def start(self) -> None:
        if self._after_id is not None:
            return
        self._load_tail()
        self._tick()

    def stop(self) -> None:
        if self._after_id is not None:
            try:
                self.after_cancel(self._after_id)
            except Exception:  # noqa: BLE001 - window may already be gone
                pass
            self._after_id = None

    def destroy(self) -> None:  # noqa: D401 - tkinter override
        self.stop()
        super().destroy()

    # -- reading ------------------------------------------------------------ #

    def _load_tail(self) -> None:
        try:
            size = self.path.stat().st_size
            with self.path.open("r", encoding="utf-8", errors="replace") as handle:
                if size > TAIL_BYTES:
                    handle.seek(size - TAIL_BYTES)
                    handle.readline()  # drop the partial first line
                content = handle.read()
                self._offset = handle.tell()
        except OSError:
            self._offset = 0
            content = ""

        self._lines.extend(content.splitlines())
        self._rerender()

    def _read_new(self) -> list[str]:
        try:
            size = self.path.stat().st_size
        except OSError:
            return []
        if size < self._offset:  # log rotated or truncated
            self._offset = 0
            self._pending = ""
        if size == self._offset:
            return []
        try:
            with self.path.open("r", encoding="utf-8", errors="replace") as handle:
                handle.seek(self._offset)
                chunk = handle.read()
                self._offset = handle.tell()
        except OSError:
            return []

        self._pending += chunk
        complete = self._pending.split("\n")
        self._pending = complete.pop()  # keep a half-written last line
        return complete

    def _tick(self) -> None:
        self._after_id = None
        if not self._paused:
            fresh = self._read_new()
            if fresh:
                self._lines.extend(fresh)
                self._append(fresh)
        self._after_id = self.after(POLL_MS, self._tick)

    # -- rendering ---------------------------------------------------------- #

    def _matches(self, line: str) -> bool:
        wanted = self._level.get()
        return wanted == "All" or _level_of(line) == wanted

    def _append(self, lines: list[str]) -> None:
        self.text.configure(state="normal")
        for line in lines:
            if self._matches(line):
                level = _level_of(line).lower()
                self.text.insert("end", line + "\n", (level,))
        self.text.configure(state="disabled")
        self._trim()
        self._scroll_end()
        self._update_count()

    def _rerender(self) -> None:
        self.text.configure(state="normal")
        self.text.delete("1.0", "end")
        for line in self._lines:
            if self._matches(line):
                self.text.insert("end", line + "\n", (_level_of(line).lower(),))
        self.text.configure(state="disabled")
        self._trim()
        self._scroll_end()
        self._update_count()

    def _trim(self) -> None:
        # Keep the widget bounded even after hours of tailing.
        line_count = int(self.text.index("end-1c").split(".")[0])
        if line_count > MAX_LINES + 200:
            self.text.configure(state="normal")
            self.text.delete("1.0", f"{line_count - MAX_LINES}.0")
            self.text.configure(state="disabled")

    def _update_count(self) -> None:
        self._count.set(
            f"{len(self._lines)} line(s) · {self.path.name}"
            + (" · PAUSED" if self._paused else " · live")
        )

    def _scroll_end(self) -> None:
        if self._follow.get():
            self.text.see("end")

    # -- buttons ------------------------------------------------------------ #

    def _toggle_pause(self) -> None:
        self._paused = not self._paused
        self._pause_button.configure(text="Resume" if self._paused else "Pause")
        self._update_count()
        # The polling chain keeps running while paused, so resuming needs no
        # extra _tick() here - doing that would start a second chain.

    def _clear(self) -> None:
        self._lines.clear()
        self._rerender()

    def _copy(self) -> None:
        try:
            self.clipboard_clear()
            self.clipboard_append(self.text.get("1.0", "end-1c"))
        except tk.TclError:
            pass

    def _open_folder(self) -> None:
        folder = self.path.parent
        try:
            folder.mkdir(parents=True, exist_ok=True)
            os.startfile(folder)  # noqa: S606 - intentional shell open
        except OSError:
            log.debug("Could not open the log folder", exc_info=True)


def open_logs(log_path: Path | None = None, block: bool = False) -> None:
    """Show the log in its own small window."""
    if block:
        _run_window(log_path)
        return
    threading.Thread(
        target=_run_window, args=(log_path,), daemon=True, name="log-window"
    ).start()


def _run_window(log_path: Path | None) -> None:
    try:
        root = tk.Tk()
    except Exception as exc:  # noqa: BLE001
        log.error("Log window unavailable: %s", exc)
        return

    target = Path(log_path) if log_path else paths.LOG_FILE
    root.title(f"UPSGuard - live log ({target.name})")
    root.geometry("900x520")
    root.minsize(560, 320)

    viewer = LogViewer(root, target, height=24)
    viewer.pack(fill="both", expand=True, padx=10, pady=(10, 4))

    ttk.Button(root, text="Close", command=root.destroy).pack(
        anchor="e", padx=10, pady=(0, 10)
    )
    root.protocol("WM_DELETE_WINDOW", root.destroy)
    root.mainloop()
