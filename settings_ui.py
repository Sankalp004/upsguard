"""Native settings window (Tkinter), so config.json is not something you hand-edit.

Opened from the tray ("Settings...") or with `--settings`. Saving writes
`config.json` and asks the running monitor to reload, so plug/Telegram changes
take effect without restarting the app.

Tkinter ships with CPython and is bundled by PyInstaller, so this works in the
frozen exe with no extra runtime.
"""

from __future__ import annotations

import copy
import json
import logging
import os
import sys
import threading
import time
import tkinter as tk
from pathlib import Path
from tkinter import messagebox, simpledialog, ttk

import actions
import autostart
import paths
import permissions
import probe
import quiet
import telegram_names
from log_ui import LogViewer

log = logging.getLogger("upsguard")

# One settings window per process (see open_settings).
_WINDOW_LOCK = threading.Lock()
_WINDOW_ROOT = None
_WINDOW_STARTING = False
_WINDOW_MUTEX = None
WINDOW_TITLE = f"{paths.APP_NAME} settings"

PAD = {"padx": 8, "pady": 5}
ENTRY_WIDTH = 46


# --------------------------------------------------------------------------- #
# Layout helpers
# --------------------------------------------------------------------------- #


class Scrollable(ttk.Frame):
    """A vertically scrolling area; keeps tall tabs usable on small screens."""

    def __init__(self, master) -> None:
        super().__init__(master)
        self.canvas = tk.Canvas(self, highlightthickness=0, borderwidth=0)
        bar = ttk.Scrollbar(self, orient="vertical", command=self.canvas.yview)
        self.canvas.configure(yscrollcommand=bar.set)

        self.body = ttk.Frame(self.canvas)
        self._window = self.canvas.create_window((0, 0), window=self.body, anchor="nw")

        self.canvas.pack(side="left", fill="both", expand=True)
        bar.pack(side="right", fill="y")

        self.body.bind(
            "<Configure>",
            lambda _event: self.canvas.configure(scrollregion=self.canvas.bbox("all")),
        )
        self.canvas.bind(
            "<Configure>",
            lambda event: self.canvas.itemconfigure(self._window, width=event.width),
        )
        self.canvas.bind("<Enter>", self._bind_wheel)
        self.canvas.bind("<Leave>", self._unbind_wheel)

    def _bind_wheel(self, _event=None) -> None:
        self.canvas.bind_all("<MouseWheel>", self._on_wheel)

    def _unbind_wheel(self, _event=None) -> None:
        self.canvas.unbind_all("<MouseWheel>")

    def _on_wheel(self, event) -> None:
        self.canvas.yview_scroll(int(-event.delta / 120), "units")


def _section(parent, title: str, subtitle: str = "") -> ttk.LabelFrame:
    frame = ttk.LabelFrame(parent, text=title, padding=(10, 6))
    frame.pack(fill="x", padx=10, pady=(8, 2))
    if subtitle:
        ttk.Label(frame, text=subtitle, foreground="#4b5563", justify="left").grid(
            row=0, column=0, columnspan=3, sticky="w", pady=(0, 6)
        )
        frame._first_row = 1  # type: ignore[attr-defined]
    else:
        frame._first_row = 0  # type: ignore[attr-defined]
    frame.columnconfigure(1, weight=1)
    return frame


def _row(frame, row: int, label: str) -> int:
    ttk.Label(frame, text=label).grid(row=row, column=0, sticky="w", **PAD)
    return row


def _entry(frame, row: int, label: str, value, width: int = ENTRY_WIDTH, show: str = ""):
    var = tk.StringVar(value="" if value is None else str(value))
    _row(frame, row, label)
    entry = ttk.Entry(frame, textvariable=var, width=width, show=show)
    entry.grid(row=row, column=1, sticky="ew", **PAD)
    return var


def _secret_entry(frame, row: int, label: str, value, hint: str = ""):
    """Password-style entry: masked by default, 'Show' reveals the plaintext."""
    var = tk.StringVar(value="" if value is None else str(value))
    _row(frame, row, label)
    entry = ttk.Entry(frame, textvariable=var, width=ENTRY_WIDTH - 6, show="*")
    entry.grid(row=row, column=1, sticky="ew", **PAD)
    show = tk.BooleanVar(value=False)

    def _toggle() -> None:
        entry.configure(show="" if show.get() else "*")

    ttk.Checkbutton(frame, text="Show", variable=show, command=_toggle).grid(
        row=row, column=2, sticky="w", padx=(4, 0)
    )
    if hint:
        ttk.Label(frame, text=hint, foreground="#6b7280").grid(
            row=row + 1, column=0, columnspan=3, sticky="w", **PAD
        )
    return var


def _spin(
    frame,
    row: int,
    label: str,
    value,
    low: float,
    high: float,
    suffix: str = "",
    increment: float = 1,
):
    if isinstance(value, float) and not float(value).is_integer():
        initial = f"{float(value):g}"
    else:
        initial = str(int(value))
    var = tk.StringVar(value=initial)
    _row(frame, row, label)
    holder = ttk.Frame(frame)
    holder.grid(row=row, column=1, sticky="w", **PAD)
    ttk.Spinbox(
        holder,
        from_=low,
        to=high,
        increment=increment,
        textvariable=var,
        width=8,
        justify="right",
    ).pack(side="left")
    if suffix:
        ttk.Label(holder, text=suffix).pack(side="left", padx=(6, 0))
    return var


def _check(frame, row: int, label: str, value, hint: str = "") -> tk.BooleanVar:
    var = tk.BooleanVar(value=bool(value))
    box = ttk.Checkbutton(frame, text=label, variable=var)
    box.grid(row=row, column=0, columnspan=2, sticky="w", **PAD)
    if hint:
        ttk.Label(frame, text=hint, foreground="#6b7280").grid(
            row=row, column=2, sticky="w", **PAD
        )
    return var


def _combo(frame, row: int, label: str, value, choices: list[str], width: int = 18):
    var = tk.StringVar(value=str(value))
    _row(frame, row, label)
    ttk.Combobox(
        frame, textvariable=var, values=choices, state="readonly", width=width
    ).grid(row=row, column=1, sticky="w", **PAD)
    return var


def _int(var: tk.StringVar, default: int) -> int:
    try:
        return int(str(var.get()).strip())
    except (ValueError, tk.TclError):
        return default


def _float(var: tk.StringVar, default: float) -> float:
    try:
        return float(str(var.get()).strip())
    except (ValueError, tk.TclError):
        return default


def _ids(*values) -> set[int]:
    """Parse ids from lists or comma text, ignoring anything non-numeric."""
    found: set[int] = set()
    for value in values:
        if value is None:
            continue
        items = value if isinstance(value, (list, tuple, set)) else str(value).split(",")
        for item in items:
            try:
                found.add(int(str(item).strip().lstrip("@")))
            except (TypeError, ValueError):
                continue
    return found


def _merged_grants(telegram: dict) -> dict[str, list[str]]:
    """Everyone but the owner, with rights from users + legacy lists."""
    owners = _ids(telegram.get("chat_id"), telegram.get("owner_id"))
    allowed = _ids(telegram.get("allowed_users"))
    admins = _ids(telegram.get("admins"))
    merged: dict[str, set[str]] = {}
    for key, value in (telegram.get("users") or {}).items():
        try:
            user_id = int(key)
        except (TypeError, ValueError):
            continue
        merged.setdefault(str(user_id), set()).update(permissions.normalize(value))
    for user_id in allowed:
        merged.setdefault(str(user_id), set()).update(permissions.DEFAULT)
    for user_id in admins:
        merged.setdefault(str(user_id), set()).update(permissions.ALL)
    for owner in owners:
        merged.pop(str(owner), None)
    return {
        user_id: [name for name in permissions.ORDER if name in perms]
        for user_id, perms in merged.items()
    }


class UserList(ttk.Frame):
    """Allowed Telegram accounts, and what each person may do.

    Rights come from permissions.py. The list shows a compact summary; the
    editor is a checkbox dialog, with presets for the common combinations.
    Telegram only gives us a numeric id, which nobody can remember, so the name
    column is filled from the cache in config and refreshed with `getChat`.
    """

    def __init__(self, master, users, names=None, token_getter=None) -> None:
        super().__init__(master)
        self.names = {
            str(key): str(value)
            for key, value in (names or {}).items()
            if str(value).strip()
        }
        self.token_getter = token_getter or (lambda: "")
        self.grants: dict[str, set[str]] = {
            str(user_id): set(permissions.normalize(perms))
            for user_id, perms in (users or {}).items()
        }
        self.tree = ttk.Treeview(
            self,
            columns=("id", "name", "rights"),
            show="headings",
            height=5,
            selectmode="browse",
        )
        self.tree.heading("id", text="Telegram id")
        self.tree.heading("name", text="Name")
        self.tree.heading("rights", text="Can")
        self.tree.column("id", width=115, anchor="w")
        self.tree.column("name", width=190, anchor="w")
        self.tree.column("rights", width=250, anchor="w")
        self.tree.pack(side="left", fill="both", expand=True)

        for user_id in sorted(self.grants):
            self._insert(user_id)

        buttons = ttk.Frame(self)
        buttons.pack(side="left", fill="y", padx=(8, 0))
        ttk.Button(buttons, text="Add...", width=15, command=self._add).pack(fill="x")
        ttk.Button(
            buttons, text="Edit rights...", width=15, command=self._edit_rights
        ).pack(fill="x", pady=(6, 0))
        ttk.Button(buttons, text="Remove", width=15, command=self._remove).pack(
            fill="x", pady=(6, 0)
        )
        ttk.Button(
            buttons, text="Refresh names", width=15, command=self._refresh_names
        ).pack(fill="x", pady=(6, 0))

    # -- rows --------------------------------------------------------------- #

    def _insert(self, user_id: str) -> None:
        self.tree.insert(
            "",
            "end",
            values=(
                user_id,
                self.names.get(str(user_id)) or "(unknown)",
                permissions.summary(self.grants.get(str(user_id), set())),
            ),
        )

    def _refresh_row(self, user_id: str) -> None:
        item = self._find(user_id)
        if item is None:
            return
        values = list(self.tree.item(item, "values"))
        values[2] = permissions.summary(self.grants.get(str(user_id), set()))
        self.tree.item(item, values=values)

    def _find(self, user_id: str) -> str | None:
        for item in self.tree.get_children():
            if str(self.tree.item(item, "values")[0]) == str(user_id):
                return item
        return None

    def _set_name(self, user_id: str, name: str) -> None:
        if not self.winfo_exists():
            return
        item = self._find(user_id)
        if item is None:
            return
        values = list(self.tree.item(item, "values"))
        values[1] = name or "(unknown)"
        self.tree.item(item, values=values)
        if name:
            self.names[str(user_id)] = name

    def _resolve(self, user_id: str) -> None:
        token = str(self.token_getter() or "").strip()
        if not token:
            return

        def work() -> None:
            name, _error = telegram_names.fetch_chat_info(token, user_id)
            if name:
                # Tk is not thread-safe: hop back onto the UI thread.
                self.after(0, lambda: self._set_name(str(user_id), name))

        threading.Thread(target=work, daemon=True, name="tg-name").start()

    def _refresh_names(self) -> None:
        for item in self.tree.get_children():
            self._resolve(str(self.tree.item(item, "values")[0]))

    PRESET_CHOICES = {
        "Viewer - status only": "viewer",
        "Operator - status, alarm, sessions, audio": "operator",
        "Power user - everything but shell": "poweruser",
        "Everything, including shell": "all",
    }

    def _add(self) -> None:
        dialog = tk.Toplevel(self)
        dialog.title("Add a Telegram user")
        dialog.transient(self.winfo_toplevel())
        dialog.resizable(False, False)
        dialog.grab_set()

        ttk.Label(dialog, text="Telegram user id", padding=(12, 10, 12, 2)).grid(
            row=0, column=0, sticky="w"
        )
        id_var = tk.StringVar()
        entry = ttk.Entry(dialog, textvariable=id_var, width=26)
        entry.grid(row=1, column=0, padx=12, sticky="w")
        entry.focus_set()

        ttk.Label(
            dialog,
            text=(
                "The name is looked up automatically once that account has\n"
                "messaged the bot. Until then it shows as (unknown)."
            ),
            foreground="#6b7280",
            justify="left",
        ).grid(row=2, column=0, padx=12, pady=(4, 8), sticky="w")

        preset_var = tk.StringVar(value=list(self.PRESET_CHOICES)[0])
        ttk.Combobox(
            dialog,
            textvariable=preset_var,
            values=list(self.PRESET_CHOICES),
            state="readonly",
            width=38,
        ).grid(row=3, column=0, padx=12, sticky="w")
        ttk.Label(
            dialog,
            text="Fine-tune later with Edit rights...",
            foreground="#6b7280",
        ).grid(row=4, column=0, padx=12, pady=(2, 0), sticky="w")

        def commit() -> None:
            value = id_var.get().strip()
            if not value.isdigit():
                messagebox.showwarning(
                    "Telegram", "A user id is a number, e.g. 864105847.", parent=dialog
                )
                return
            if self._find(value) is not None:
                messagebox.showinfo("Telegram", "That id is already in the list.", parent=dialog)
                return
            preset = self.PRESET_CHOICES[preset_var.get()]
            self.grants[value] = set(permissions.PRESETS[preset])
            self._insert(value)
            self._resolve(value)
            dialog.destroy()

        row = ttk.Frame(dialog)
        row.grid(row=5, column=0, padx=12, pady=12, sticky="e")
        ttk.Button(row, text="Cancel", command=dialog.destroy).pack(side="right")
        ttk.Button(row, text="Add", command=commit).pack(side="right", padx=(0, 6))
        dialog.bind("<Return>", lambda _event: commit())
        dialog.bind("<Escape>", lambda _event: dialog.destroy())

    def _remove(self) -> None:
        for item in self.tree.selection():
            user_id = str(self.tree.item(item, "values")[0])
            self.grants.pop(user_id, None)
            self.tree.delete(item)

    def _selected_id(self) -> str | None:
        selection = self.tree.selection()
        if not selection:
            messagebox.showinfo("Telegram", "Pick a person in the list first.", parent=self)
            return None
        return str(self.tree.item(selection[0], "values")[0])

    def _edit_rights(self) -> None:
        user_id = self._selected_id()
        if user_id is None:
            return
        current = set(self.grants.get(user_id, permissions.DEFAULT))

        dialog = tk.Toplevel(self)
        dialog.title(f"Rights for {user_id}")
        dialog.transient(self.winfo_toplevel())
        dialog.resizable(False, False)
        dialog.grab_set()

        ttk.Label(
            dialog,
            text=f"What may {self.names.get(user_id) or user_id} do?",
            padding=(12, 10, 12, 4),
        ).grid(row=0, column=0, columnspan=3, sticky="w")

        vars: dict[str, tk.BooleanVar] = {}
        for index, name in enumerate(permissions.ORDER):
            var = tk.BooleanVar(value=name in current)
            vars[name] = var
            ttk.Checkbutton(
                dialog,
                text=f"{name} - {permissions.CATALOG[name]}",
                variable=var,
            ).grid(row=index + 1, column=0, columnspan=3, padx=12, sticky="w")

        def apply_preset(preset: str) -> None:
            chosen = permissions.PRESETS[preset]
            for name, var in vars.items():
                var.set(name in chosen)

        presets = ttk.Frame(dialog)
        presets.grid(row=len(permissions.ORDER) + 1, column=0, columnspan=3, padx=12, pady=(8, 0), sticky="w")
        for label, preset in (
            ("Viewer", "viewer"),
            ("Operator", "operator"),
            ("Power user", "poweruser"),
            ("Everything", "all"),
        ):
            ttk.Button(
                presets, text=label, width=11, command=lambda p=preset: apply_preset(p)
            ).pack(side="left", padx=(0, 4))

        def commit() -> None:
            self.grants[user_id] = {
                name for name, var in vars.items() if var.get()
            }
            self._refresh_row(user_id)
            dialog.destroy()

        row = ttk.Frame(dialog)
        row.grid(
            row=len(permissions.ORDER) + 2,
            column=0,
            columnspan=3,
            padx=12,
            pady=12,
            sticky="e",
        )
        ttk.Button(row, text="Cancel", command=dialog.destroy).pack(side="right")
        ttk.Button(row, text="Save", command=commit).pack(side="right", padx=(0, 6))
        dialog.bind("<Escape>", lambda _event: dialog.destroy())

    def values(self) -> tuple[dict[str, list[str]], dict[str, str]]:
        """Rights per user id, plus any names learned while this window was open."""
        grants: dict[str, list[str]] = {}
        names: dict[str, str] = {}
        for item in self.tree.get_children():
            user_id, name, _summary = self.tree.item(item, "values")
            user_id = str(user_id)
            chosen = self.grants.get(user_id, set())
            grants[user_id] = [
                right for right in permissions.ORDER if right in chosen
            ]
            if str(name).strip() and str(name) != "(unknown)":
                names[user_id] = str(name).strip()
        return grants, names


# --------------------------------------------------------------------------- #
# Window
# --------------------------------------------------------------------------- #


def open_settings(
    config: dict, monitor=None, block: bool = False, config_path=None
) -> None:
    """Show the window, or bring the existing one to the front.

    The tray calls this from its own thread, so the default spawns a thread and
    returns immediately. `--settings` passes block=True to wait for the window.

    There is deliberately only **one** settings window per process: a left
    click on the tray icon is the default menu action, and without this guard
    every click stacked another window (and another Tk root) on top.
    """
    target = Path(config_path) if config_path else paths.CONFIG_FILE
    if block:
        _run(config, monitor, target)
        return

    global _WINDOW_STARTING
    with _WINDOW_LOCK:
        if _WINDOW_ROOT is not None:
            _focus_window()
            return
        if _WINDOW_STARTING:
            return  # a window is being built right now
        _WINDOW_STARTING = True

    threading.Thread(
        target=_run_thread, args=(config, monitor, target), daemon=True, name="settings-ui"
    ).start()


def _run_thread(config: dict, monitor, config_path: Path) -> None:
    """Build the window, and never leave the singleton flag stuck on a crash."""
    global _WINDOW_ROOT, _WINDOW_STARTING
    try:
        _run(config, monitor, config_path)
    except Exception:  # noqa: BLE001 - a broken window must not wedge the tray
        log.exception("Settings window could not be built")
        with _WINDOW_LOCK:
            root = _WINDOW_ROOT
            _WINDOW_ROOT = None
        if root is not None:
            try:
                root.destroy()
            except Exception:  # noqa: BLE001
                pass
    finally:
        with _WINDOW_LOCK:
            _WINDOW_STARTING = False
        _release_window_mutex()


def _focus_window() -> bool:
    """Raise the existing window without touching Tk from another thread."""
    if sys.platform != "win32":
        return False
    try:
        import ctypes

        user32 = ctypes.windll.user32
        hwnd = user32.FindWindowW(None, WINDOW_TITLE)
        if not hwnd:
            return False
        user32.ShowWindow(hwnd, 9)  # SW_RESTORE
        user32.SetForegroundWindow(hwnd)
        return True
    except Exception:  # noqa: BLE001 - focusing is best effort
        return False


def _acquire_window_mutex() -> bool:
    """One settings window per Windows session, even across processes."""
    if sys.platform != "win32":
        return True
    global _WINDOW_MUTEX
    try:
        import ctypes

        kernel32 = ctypes.windll.kernel32
        kernel32.CreateMutexW.restype = ctypes.c_void_p
        handle = kernel32.CreateMutexW(None, False, "Local\\UPSGuardSettingsWindow")
        if not handle:
            return True  # fall back to the in-process guard
        if kernel32.GetLastError() == 183:  # ERROR_ALREADY_EXISTS
            kernel32.CloseHandle(handle)
            return False
        _WINDOW_MUTEX = handle
        return True
    except Exception:  # noqa: BLE001 - never block the window over this
        return True


def _release_window_mutex() -> None:
    global _WINDOW_MUTEX
    handle, _WINDOW_MUTEX = _WINDOW_MUTEX, None
    if handle and sys.platform == "win32":
        try:
            import ctypes

            ctypes.windll.kernel32.CloseHandle(handle)
        except Exception:  # noqa: BLE001
            pass


def _run(config: dict, monitor, config_path: Path) -> None:
    global _WINDOW_ROOT, _WINDOW_STARTING
    if not _acquire_window_mutex():
        # Another process already has the window (usually the tray).
        _focus_window()
        with _WINDOW_LOCK:
            _WINDOW_STARTING = False
        return
    try:
        root = tk.Tk()
    except Exception as exc:  # noqa: BLE001 - no tkinter in a stripped build
        _release_window_mutex()
        with _WINDOW_LOCK:
            _WINDOW_STARTING = False
        log.error("Settings window unavailable: %s", exc)
        return

    with _WINDOW_LOCK:
        _WINDOW_ROOT = root
        _WINDOW_STARTING = False

    style = ttk.Style(root)
    if "vista" in style.theme_names():
        style.theme_use("vista")
    try:
        style.configure("Title.TLabel", font=("Segoe UI Semibold", 15))
        style.configure("Sub.TLabel", foreground="#4b5563")
        style.configure("Status.TLabel", foreground="#4b5563")
    except tk.TclError:
        pass

    root.title(f"{paths.APP_NAME} settings")
    root.geometry("820x720")
    root.minsize(720, 560)
    try:
        root.attributes("-topmost", True)
    except tk.TclError:
        pass

    cfg = copy.deepcopy(config)
    plug = cfg.setdefault("plug", {})
    detection = cfg.setdefault("detection", {})
    shutdown = cfg.setdefault("shutdown", {})
    notify = cfg.setdefault("notify", {})
    channels = notify.setdefault("channels", {})
    telegram = channels.setdefault("telegram", {})
    ntfy = channels.setdefault("ntfy", {})
    webhook = channels.setdefault("webhook", {})
    email = channels.setdefault("email", {})
    logging_cfg = cfg.setdefault("logging", {})

    # -- header ------------------------------------------------------------- #
    header = ttk.Frame(root, padding=(14, 12, 14, 4))
    header.pack(fill="x")
    ttk.Label(header, text="UPSGuard", style="Title.TLabel").pack(anchor="w")
    ttk.Label(
        header,
        text=(
            "Watches your smart plugs and protects this PC when mains power fails. "
            "Changes apply as soon as you save."
        ),
        style="Sub.TLabel",
        wraplength=760,
        justify="left",
    ).pack(anchor="w", pady=(2, 0))

    notebook = ttk.Notebook(root)
    notebook.pack(fill="both", expand=True, padx=12, pady=(6, 0))

    # ===================================================================== #
    # Plugs
    # ===================================================================== #
    plugs_tab = ttk.Frame(notebook)
    notebook.add(plugs_tab, text="  Plugs  ")

    plugs_box = _section(
        plugs_tab,
        "Mains sensors",
        "An outage is declared only when every plug below stops answering. "
        "Add wall-powered plugs only - never a plug on the UPS output: it stays "
        "alive during an outage and would hide it.",
    )
    r = plugs_box._first_row
    host_var = _entry(plugs_box, r, "Primary plug (IP or hostname)", plug.get("host", ""))
    extra_var = _entry(
        plugs_box,
        r + 1,
        "More plugs (comma separated)",
        ", ".join(plug.get("extra_hosts") or []),
    )
    _row(plugs_box, r + 2, "Names shown in alerts and /plugs")
    names_wrap = ttk.Frame(plugs_box)
    names_wrap.grid(row=r + 2, column=1, columnspan=2, sticky="ew", **PAD)
    names_tree = ttk.Treeview(
        names_wrap,
        columns=("number", "name", "host", "mac"),
        show="headings",
        height=4,
        selectmode="browse",
    )
    for key, title, width, stretch in (
        ("number", "#", 34, False),
        ("name", "Name", 170, True),
        ("host", "Address", 130, False),
        ("mac", "Hardware (MAC)", 150, False),
    ):
        names_tree.heading(key, text=title)
        names_tree.column(key, width=width, anchor="w", stretch=stretch)
    names_tree.pack(side="left", fill="both", expand=True)
    ttk.Scrollbar(names_wrap, orient="vertical", command=names_tree.yview).pack(
        side="right", fill="y"
    )

    def current_hosts() -> list[str]:
        hosts = [
            host_var.get().strip(),
            *[part.strip() for part in extra_var.get().split(",") if part.strip()],
        ]
        return list(dict.fromkeys(host for host in hosts if host))

    def mac_for(host: str) -> str:
        mac = (plug.get("macs") or {}).get(host)
        if not mac and host == host_var.get().strip():
            mac = mac_var.get().strip()
        return probe.normalise_mac(mac) or ""

    def label_for(host: str, mac: str) -> str:
        labels = plug.get("labels") or {}
        if mac and labels.get(mac):
            return str(labels[mac])
        return str(labels.get(host) or "")

    name_rows: list[dict] = []

    def redraw_names() -> None:
        for item in names_tree.get_children():
            names_tree.delete(item)
        for index, row in enumerate(name_rows):
            names_tree.insert(
                "",
                "end",
                iid=str(index),
                values=(
                    index + 1,
                    row["name"] or "(unnamed)",
                    row["host"],
                    row["mac"] or "not seen yet",
                ),
            )

    def fill_names(keep: bool = True) -> None:
        previous = {row["host"]: row["name"] for row in name_rows} if keep else {}
        name_rows.clear()
        for host in current_hosts():
            mac = mac_for(host)
            name = previous.get(host)
            if name is None:
                name = label_for(host, mac)
            name_rows.append({"host": host, "mac": mac, "name": name})
        redraw_names()

    def rename_selected() -> None:
        selection = names_tree.selection()
        if not selection:
            messagebox.showinfo(
                "Pick a plug", "Select a plug in the list first.", parent=root
            )
            return
        row = name_rows[int(selection[0])]
        value = simpledialog.askstring(
            "Name this plug",
            f"What should {row['host']} be called?",
            initialvalue=row["name"],
            parent=root,
        )
        if value is None:
            return
        row["name"] = value.strip()[:32]
        redraw_names()

    def clear_selected() -> None:
        selection = names_tree.selection()
        if not selection:
            messagebox.showinfo(
                "Pick a plug", "Select a plug in the list first.", parent=root
            )
            return
        name_rows[int(selection[0])]["name"] = ""
        redraw_names()

    names_tree.bind("<Double-1>", lambda _event: rename_selected())

    name_buttons = ttk.Frame(plugs_box)
    name_buttons.grid(row=r + 3, column=1, columnspan=2, sticky="w", **PAD)
    ttk.Button(name_buttons, text="Rename...", command=rename_selected).pack(side="left")
    ttk.Button(name_buttons, text="Clear name", command=clear_selected).pack(
        side="left", padx=(8, 0)
    )
    ttk.Button(
        name_buttons, text="Refresh list", command=lambda: fill_names(keep=True)
    ).pack(side="left", padx=(8, 0))
    ttk.Label(
        plugs_box,
        text=(
            "Names follow the plug's MAC, not its IP, so a router reboot that "
            "changes the address keeps the name."
        ),
        foreground="#6b7280",
        wraplength=430,
        justify="left",
    ).grid(row=r + 4, column=1, columnspan=2, sticky="w", **PAD)

    mac_var = _entry(plugs_box, r + 5, "Expected MAC (optional)", plug.get("mac") or "")
    timeout_var = _spin(
        plugs_box,
        r + 6,
        "Probe timeout",
        float(plug.get("timeout_seconds", 1.5)),
        0.5,
        10,
        "seconds",
        increment=0.5,
    )
    ping_var = _check(
        plugs_box, r + 7, "Also ping the plugs (ICMP)", plug.get("ping_enabled", True)
    )
    fill_names(keep=False)

    check_box = _section(plugs_tab, "Connection test")
    check_status = tk.StringVar(value="Not checked yet.")
    ttk.Label(
        check_box,
        textvariable=check_status,
        justify="left",
        wraplength=640,
        foreground="#111827",
    ).grid(row=0, column=0, columnspan=2, sticky="w", **PAD)
    check_button = ttk.Button(check_box, text="Check plugs now")
    check_button.grid(row=1, column=0, sticky="w", **PAD)

    # ===================================================================== #
    # Shutdown
    # ===================================================================== #
    shutdown_scroll = Scrollable(notebook)
    notebook.add(shutdown_scroll, text="  Shutdown  ")
    shutdown_tab = shutdown_scroll.body

    timer_box = _section(shutdown_tab, "Automatic shutdown")
    r = timer_box._first_row
    timer_var = _check(
        timer_box,
        r,
        "Power the PC down after an outage",
        monitor.timer_enabled if monitor else True,
        "Off = still alerts, never powers off",
    )
    delay_var = _spin(
        timer_box,
        r + 1,
        "Wait before shutting down",
        max(1, int(shutdown.get("delay_seconds", 600)) // 60),
        1,
        720,
        "minutes",
    )
    mode_var = _combo(
        timer_box,
        r + 2,
        "What to do",
        shutdown.get("mode", "shutdown"),
        ["shutdown", "sleep", "hibernate"],
    )
    restore_var = _check(
        timer_box,
        r + 3,
        "Cancel if power comes back",
        shutdown.get("cancel_on_restore", True),
    )
    force_var = _check(
        timer_box,
        r + 4,
        "Force-close applications",
        shutdown.get("force", False),
        "Apps get no chance to save",
    )
    dry_var = _check(
        timer_box,
        r + 5,
        "Dry run (practice only, never powers off)",
        cfg.get("dry_run", False),
    )
    comment_var = _entry(
        timer_box,
        r + 6,
        "Message shown to Windows",
        shutdown.get("comment", ""),
        width=ENTRY_WIDTH,
    )

    cmd_box = _section(
        shutdown_tab,
        "Commands to run before power-off (optional)",
        "One command per line. Useful for unmounting drives or stopping a VM.",
    )
    commands_text = tk.Text(
        cmd_box, height=4, width=50, wrap="none", font=("Consolas", 9)
    )
    commands_text.grid(row=0, column=0, columnspan=3, sticky="ew", **PAD)
    commands_text.insert(
        "1.0", "\n".join(str(item) for item in shutdown.get("pre_shutdown_commands") or [])
    )

    detect_box = _section(
        shutdown_tab,
        "Detection",
        "How forgiving UPSGuard is before it believes the power is really out.",
    )
    r = detect_box._first_row
    poll_var = _spin(
        detect_box,
        r,
        "Check every",
        detection.get("poll_interval_seconds", 10),
        2,
        120,
        "seconds",
    )
    threshold_var = _spin(
        detect_box,
        r + 1,
        "Failed checks before warning",
        detection.get("failure_threshold", 3),
        1,
        20,
    )
    confirm_var = _spin(
        detect_box,
        r + 2,
        "Re-check after",
        detection.get("confirm_recheck_seconds", 8),
        0,
        120,
        "seconds",
    )
    policy_var = _combo(
        detect_box,
        r + 3,
        "If the whole network is down",
        detection.get("network_down_policy", "shutdown"),
        ["shutdown", "ignore"],
    )
    lan_grace_var = _spin(
        detect_box,
        r + 4,
        "Wait while the whole LAN is down",
        detection.get("lan_down_grace_seconds", 120),
        0,
        600,
        "seconds (0 = off)",
    )
    snooze_var = _spin(
        detect_box,
        r + 5,
        "Quiet time after Cancel",
        detection.get("cancel_snooze_seconds", 300),
        0,
        3600,
        "seconds (0 = off)",
    )
    partial_var = _spin(
        detect_box,
        r + 6,
        "Warn if one plug stays missing",
        detection.get("partial_alert_seconds", 600),
        0,
        3600,
        "seconds (0 = off)",
    )

    # ===================================================================== #
    # Alerts
    # ===================================================================== #
    alerts_scroll = Scrollable(notebook)
    notebook.add(alerts_scroll, text="  Alerts  ")
    alerts = alerts_scroll.body

    desktop_box = _section(alerts, "On this PC")
    r = desktop_box._first_row
    overlay_var = _check(
        desktop_box, r, "Full-screen warning", notify.get("desktop_overlay", True)
    )
    beep_var = _spin(
        desktop_box, r + 1, "Beep for", notify.get("beep_seconds", 5), 0, 60, "seconds"
    )
    repeat_var = _spin(
        desktop_box,
        r + 2,
        "Repeat reminder every",
        max(0, int(notify.get("repeat_every_seconds", 180)) // 60),
        0,
        240,
        "minutes (0 = never)",
    )
    startup_var = _check(
        desktop_box,
        r + 3,
        "Tell me on Telegram when the PC starts",
        notify.get("announce_startup", True),
    )
    shutdown_var = _check(
        desktop_box,
        r + 4,
        "Tell me on Telegram just before it powers off",
        notify.get("announce_shutdown", True),
        "This is the message that proves it really went down",
    )
    session_end_var = _check(
        desktop_box,
        r + 5,
        "Also report Windows shutdowns, restarts and logoff",
        notify.get("announce_session_end", True),
        "Catches Start-menu shutdowns and Windows Update, not only UPSGuard's own",
    )

    dnd = notify.get("dnd") or {}
    dnd_box = _section(
        alerts,
        "Alarm DND (this PC)",
        "Silences the loud local alarm. Telegram alerts are never affected.",
    )
    r = dnd_box._first_row
    dnd_on = _check(
        dnd_box, r, "Use quiet hours on a schedule", dnd.get("enabled", False)
    )
    dnd_start = _entry(dnd_box, r + 1, "Quiet from (HH:MM)", dnd.get("start", "22:00"))
    dnd_end = _entry(dnd_box, r + 2, "Until (HH:MM)", dnd.get("end", "07:00"))

    days_row = ttk.Frame(dnd_box)
    days_row.grid(row=r + 3, column=0, columnspan=3, sticky="w", **PAD)
    ttk.Label(days_row, text="Days").pack(side="left", padx=(0, 8))
    selected_days = quiet.parse_days(dnd.get("days"))
    day_vars: list[tk.BooleanVar] = []
    for index, day in enumerate(quiet.DAY_NAMES):
        var = tk.BooleanVar(value=(index in selected_days) if selected_days else True)
        day_vars.append(var)
        ttk.Checkbutton(days_row, text=day, variable=var).pack(side="left", padx=(0, 4))

    dnd_silent_label = "Silent - no beep, the toast still shows"
    dnd_all_label = "Completely quiet - no beep and no toast"
    dnd_mode = _combo(
        dnd_box,
        r + 4,
        "During quiet hours",
        dnd_silent_label if dnd.get("mode", "silent") != "all" else dnd_all_label,
        [dnd_silent_label, dnd_all_label],
    )
    dnd_keep = _check(
        dnd_box,
        r + 5,
        "Still beep if the power actually fails",
        dnd.get("keep_critical", False),
        "Leave this off for total silence during quiet hours",
    )

    def dnd_values() -> dict:
        days = [index for index, var in enumerate(day_vars) if var.get()]
        return {
            "enabled": bool(dnd_on.get()),
            "start": quiet.format_hhmm(quiet.parse_hhmm(dnd_start.get(), 22 * 60)),
            "end": quiet.format_hhmm(quiet.parse_hhmm(dnd_end.get(), 7 * 60)),
            "days": [] if len(days) == 7 else days,
            "mode": quiet.MODE_SILENT if dnd_mode.get() == dnd_silent_label else quiet.MODE_ALL,
            "keep_critical": bool(dnd_keep.get()),
        }

    dnd_status = tk.StringVar(value=quiet.status_text(dnd))

    def refresh_dnd_status() -> None:
        dnd_status.set(quiet.status_text(dnd_values()))

    def mute_now(minutes: float, mode: str = quiet.MODE_SILENT) -> None:
        quiet.mute(minutes, mode)
        refresh_dnd_status()

    dnd_buttons = ttk.Frame(dnd_box)
    dnd_buttons.grid(row=r + 6, column=0, columnspan=3, sticky="w", **PAD)
    ttk.Button(
        dnd_buttons, text="Silence 1 hour", command=lambda: mute_now(60)
    ).pack(side="left")
    ttk.Button(
        dnd_buttons, text="Silence 4 hours", command=lambda: mute_now(240)
    ).pack(side="left", padx=(6, 0))
    ttk.Button(
        dnd_buttons, text="Until I turn it back on", command=lambda: mute_now(0)
    ).pack(side="left", padx=(6, 0))
    ttk.Button(
        dnd_buttons,
        text="Alarm back on",
        command=lambda: (quiet.clear(), refresh_dnd_status()),
    ).pack(side="left", padx=(6, 0))

    ttk.Label(
        dnd_box,
        textvariable=dnd_status,
        foreground="#4b5563",
        wraplength=620,
        justify="left",
    ).grid(row=r + 7, column=0, columnspan=3, sticky="w", **PAD)
    ttk.Label(
        dnd_box,
        text=(
            "DND only silences this PC. Outages, starts and shutdowns still reach "
            "Telegram, and the full-screen warning keeps its own switch above."
        ),
        foreground="#6b7280",
        wraplength=620,
        justify="left",
    ).grid(row=r + 8, column=0, columnspan=3, sticky="w", **PAD)

    tg_box = _section(
        alerts,
        "Telegram (alerts + remote control)",
        "Send /menu to the bot for buttons. Only the owner id below may command it.",
    )
    r = tg_box._first_row
    tg_on = _check(tg_box, r, "Enable Telegram", telegram.get("enabled", False))
    tg_token = _entry(
        tg_box, r + 1, "Bot token", telegram.get("bot_token", "")
    )
    tg_chat = _entry(tg_box, r + 2, "Chat id (where alerts go)", telegram.get("chat_id", ""))
    tg_owner = _entry(
        tg_box,
        r + 3,
        "Owner id (only this account may control)",
        telegram.get("owner_id", ""),
    )
    tg_cancel = _check(
        tg_box,
        r + 4,
        "Allow cancel from the phone (button and /cancel)",
        telegram.get("allow_cancel", True),
    )
    tg_exec = _secret_entry(
        tg_box,
        r + 5,
        "Exec password (/run)",
        telegram.get("exec_password", ""),
        hint="Empty disables /run. You send it once per session on the bot.",
    )
    tg_exec_admin = _secret_entry(
        tg_box,
        r + 7,
        "Admin exec password (/run admin)",
        telegram.get("exec_admin_password", ""),
        hint="Optional. Only works while UPSGuard itself runs elevated.",
    )
    ttk.Label(tg_box, text="Other people (optional)").grid(
        row=r + 9, column=0, columnspan=3, sticky="w", padx=8, pady=(8, 0)
    )
    users = UserList(
        tg_box,
        _merged_grants(telegram),
        names=telegram.get("names"),
        token_getter=lambda: tg_token.get().strip(),
    )
    users.grid(row=r + 10, column=0, columnspan=3, sticky="ew", **PAD)
    ttk.Label(
        tg_box,
        text=(
            "The chat id and owner id above are the owner and always have every "
            "right. Everyone else starts from a preset here and can be tuned "
            "under Edit rights, or from the bot with /users."
        ),
        foreground="#6b7280",
        wraplength=620,
        justify="left",
    ).grid(row=r + 11, column=0, columnspan=3, sticky="w", **PAD)
    ttk.Label(
        tg_box,
        text="Tip: run  UPSGuard.exe --telegram-id  then message the bot to learn both ids.",
        foreground="#6b7280",
        wraplength=620,
        justify="left",
    ).grid(row=r + 12, column=0, columnspan=3, sticky="w", **PAD)

    ttk.Label(
        tg_box,
        text=(
            "Screen and phone are independent. Turning off the full-screen warning "
            "above only affects this PC - Telegram keeps reporting outages, starts "
            "and shutdowns."
        ),
        foreground="#4b5563",
        wraplength=620,
        justify="left",
    ).grid(row=r + 13, column=0, columnspan=3, sticky="w", **PAD)

    ntfy_box = _section(alerts, "ntfy.sh (phone push)")
    r = ntfy_box._first_row
    ntfy_on = _check(ntfy_box, r, "Enable ntfy", ntfy.get("enabled", False))
    ntfy_server = _entry(ntfy_box, r + 1, "Server", ntfy.get("server", "https://ntfy.sh"))
    ntfy_topic = _entry(ntfy_box, r + 2, "Topic", ntfy.get("topic", ""))

    hook_box = _section(alerts, "Webhook (Discord, Slack, Home Assistant)")
    r = hook_box._first_row
    hook_on = _check(hook_box, r, "Enable webhook", webhook.get("enabled", False))
    hook_url = _entry(hook_box, r + 1, "URL", webhook.get("url", ""))
    hook_format = _combo(
        hook_box,
        r + 2,
        "Payload",
        webhook.get("format", "discord"),
        ["discord", "slack", "json"],
    )

    mail_box = _section(alerts, "Email (SMTP)")
    r = mail_box._first_row
    mail_on = _check(mail_box, r, "Enable email", email.get("enabled", False))
    mail_host = _entry(mail_box, r + 1, "SMTP server", email.get("host", "smtp.gmail.com"))
    mail_port = _spin(mail_box, r + 2, "Port", email.get("port", 587), 1, 65535)
    mail_tls = _check(mail_box, r + 3, "Use STARTTLS", email.get("starttls", True))
    mail_user = _entry(mail_box, r + 4, "Username", email.get("username", ""))
    mail_pass = _entry(
        mail_box, r + 5, "Password / app password", email.get("password", ""), show="*"
    )
    mail_from = _entry(mail_box, r + 6, "From address", email.get("from", ""))
    mail_to = _entry(mail_box, r + 7, "To address", email.get("to", ""))

    # ===================================================================== #
    # General
    # ===================================================================== #
    general = ttk.Frame(notebook)
    notebook.add(general, text="  General  ")

    app_box = _section(general, "Application")
    r = app_box._first_row
    autostart_var = _check(app_box, r, "Start UPSGuard with Windows", autostart.is_enabled())
    log_level_var = _combo(
        app_box,
        r + 1,
        "Log detail",
        str(logging_cfg.get("level", "INFO")).upper(),
        ["DEBUG", "INFO", "WARNING", "ERROR"],
    )
    # The boot task is a SYSTEM scheduled task, so this only queues a UAC
    # prompt; the installer offers the same option on first install.
    boot_initial = actions.boot_task_installed()
    boot_var = _check(
        app_box,
        r + 2,
        "Watch before sign-in (boot monitor, needs administrator)",
        boot_initial,
    )

    info_box = _section(general, "Where things live")
    ttk.Label(
        info_box,
        text=f"Data folder:\n{paths.DATA_DIR}",
        justify="left",
        wraplength=600,
    ).grid(row=0, column=0, columnspan=2, sticky="w", **PAD)

    def open_path(target: Path) -> None:
        try:
            if target.exists():
                os.startfile(target)  # noqa: S606 - intentional shell open
            else:
                messagebox.showinfo("Not found", f"{target} does not exist yet.", parent=root)
        except OSError as exc:
            messagebox.showerror("Could not open", str(exc), parent=root)

    info_buttons = ttk.Frame(info_box)
    info_buttons.grid(row=1, column=0, columnspan=2, sticky="w", **PAD)
    ttk.Button(
        info_buttons, text="Open data folder", command=lambda: open_path(paths.DATA_DIR)
    ).pack(side="left")
    ttk.Button(
        info_buttons, text="Open config file", command=lambda: open_path(config_path)
    ).pack(side="left", padx=(8, 0))
    ttk.Button(
        info_buttons, text="Open log folder", command=lambda: open_path(paths.LOG_DIR)
    ).pack(side="left", padx=(8, 0))

    # ===================================================================== #
    # Logs
    # ===================================================================== #
    logs_tab = ttk.Frame(notebook)
    notebook.add(logs_tab, text="  Logs  ")
    viewer = LogViewer(logs_tab, paths.LOG_FILE, height=20)
    viewer.pack(fill="both", expand=True, padx=10, pady=10)

    # ===================================================================== #
    # Collect / save
    # ===================================================================== #
    def collect() -> dict:
        new = copy.deepcopy(cfg)

        new_plug = new.setdefault("plug", {})
        new_plug["host"] = host_var.get().strip()
        new_plug["extra_hosts"] = [
            part.strip() for part in extra_var.get().split(",") if part.strip()
        ]
        # Re-read the addresses so a name is never saved against an address that
        # is no longer configured. Names themselves live on the MAC when known.
        fill_names(keep=True)
        hosts_now = {row["host"] for row in name_rows}
        labels: dict[str, str] = {}
        for key, value in (plug.get("labels") or {}).items():
            if probe.normalise_mac(key) or key in hosts_now:
                labels[key] = str(value)
        for row in name_rows:
            labels.pop(row["host"], None)
            if row["mac"]:
                labels.pop(row["mac"], None)
        for row in name_rows:
            name = str(row["name"] or "").strip()[:32]
            if name:
                labels[row["mac"] or row["host"]] = name
        new_plug["labels"] = labels
        new_plug["macs"] = {
            row["host"]: row["mac"] for row in name_rows if row["mac"]
        }
        new_plug["mac"] = mac_var.get().strip() or None
        new_plug["timeout_seconds"] = max(0.5, min(10.0, _float(timeout_var, 1.5)))
        new_plug["ping_enabled"] = bool(ping_var.get())

        new_detection = new.setdefault("detection", {})
        new_detection["poll_interval_seconds"] = max(2, _int(poll_var, 10))
        new_detection["failure_threshold"] = max(1, _int(threshold_var, 3))
        new_detection["confirm_recheck_seconds"] = max(0, _int(confirm_var, 8))
        new_detection["network_down_policy"] = policy_var.get()
        new_detection["lan_down_grace_seconds"] = max(0, _int(lan_grace_var, 120))
        new_detection["cancel_snooze_seconds"] = max(0, _int(snooze_var, 300))
        new_detection["partial_alert_seconds"] = max(0, _int(partial_var, 600))

        new_shutdown = new.setdefault("shutdown", {})
        new_shutdown["delay_seconds"] = max(1, _int(delay_var, 10)) * 60
        new_shutdown["mode"] = mode_var.get()
        new_shutdown["cancel_on_restore"] = bool(restore_var.get())
        new_shutdown["force"] = bool(force_var.get())
        new_shutdown["comment"] = comment_var.get().strip()
        new_shutdown["pre_shutdown_commands"] = [
            line.strip()
            for line in commands_text.get("1.0", "end").splitlines()
            if line.strip()
        ]

        new_notify = new.setdefault("notify", {})
        new_notify["desktop_overlay"] = bool(overlay_var.get())
        new_notify["beep_seconds"] = max(0, _int(beep_var, 5))
        new_notify["repeat_every_seconds"] = max(0, _int(repeat_var, 3)) * 60
        new_notify["announce_startup"] = bool(startup_var.get())
        new_notify["announce_shutdown"] = bool(shutdown_var.get())
        new_notify["announce_session_end"] = bool(session_end_var.get())
        new_notify["dnd"] = dnd_values()

        new_channels = new_notify.setdefault("channels", {})
        tg = new_channels.setdefault("telegram", {})
        tg["enabled"] = bool(tg_on.get())
        tg["bot_token"] = tg_token.get().strip()
        tg["chat_id"] = tg_chat.get().strip()
        tg["owner_id"] = tg_owner.get().strip()
        tg["allow_cancel"] = bool(tg_cancel.get())
        tg["exec_password"] = tg_exec.get()
        tg["exec_admin_password"] = tg_exec_admin.get()
        grants, names = users.values()
        tg["users"] = grants
        # One rights model from here on; the old role lists are gone.
        tg["allowed_users"] = []
        tg["admins"] = []
        tg["names"] = {**(tg.get("names") or {}), **names}

        n = new_channels.setdefault("ntfy", {})
        n["enabled"] = bool(ntfy_on.get())
        n["server"] = ntfy_server.get().strip() or "https://ntfy.sh"
        n["topic"] = ntfy_topic.get().strip()

        w = new_channels.setdefault("webhook", {})
        w["enabled"] = bool(hook_on.get())
        w["url"] = hook_url.get().strip()
        w["format"] = hook_format.get()

        m = new_channels.setdefault("email", {})
        m["enabled"] = bool(mail_on.get())
        m["host"] = mail_host.get().strip()
        m["port"] = max(1, _int(mail_port, 587))
        m["starttls"] = bool(mail_tls.get())
        m["username"] = mail_user.get().strip()
        m["password"] = mail_pass.get()
        m["from"] = mail_from.get().strip()
        m["to"] = mail_to.get().strip()

        new.setdefault("logging", {})["level"] = log_level_var.get()
        new["dry_run"] = bool(dry_var.get())
        return new

    def validate(new: dict) -> str | None:
        if not new["plug"]["host"]:
            return "Enter the primary plug's IP address first."
        tg = new["notify"]["channels"]["telegram"]
        if tg["enabled"]:
            if not tg["bot_token"]:
                return "Telegram is enabled but the bot token is empty."
            if not tg["chat_id"]:
                return "Telegram is enabled but the chat id is empty."
            if not tg["owner_id"]:
                return (
                    "Telegram needs an owner id, otherwise anyone who finds the bot "
                    "could shut this PC down."
                )
            if not all(str(item).isdigit() for item in tg["users"]):
                return "Every Telegram user id must be numeric (no @names)."
        for label, value in (("from", dnd_start.get()), ("until", dnd_end.get())):
            if quiet.parse_hhmm(value, -1) < 0:
                return f"DND quiet hours: the {label} time must look like 22:00."
        mail = new["notify"]["channels"]["email"]
        if mail["enabled"] and not (mail["host"] and mail["to"] and mail["from"]):
            return "Email is enabled: fill in the SMTP server, from and to addresses."
        return None

    status_var = tk.StringVar(value="")

    def save(close: bool = True) -> bool:
        new = collect()
        problem = validate(new)
        if problem:
            messagebox.showwarning("Check these settings", problem, parent=root)
            return False

        try:
            config_path.parent.mkdir(parents=True, exist_ok=True)
            config_path.write_text(json.dumps(new, indent=2) + "\n", encoding="utf-8")
        except OSError as exc:
            messagebox.showerror("Save failed", str(exc), parent=root)
            return False

        try:
            if autostart_var.get():
                autostart.enable()
            else:
                autostart.disable()
        except OSError as exc:
            log.warning("Could not change autostart: %s", exc)

        if bool(boot_var.get()) != boot_initial:
            mode = "install-boot" if boot_var.get() else "remove-boot"
            if not actions.launch_elevated_setup(mode=mode):
                log.warning("Could not queue the boot-monitor change")

        applied = True
        if monitor is not None:
            try:
                monitor.reload_config(new)
                monitor.set_timer(bool(timer_var.get()))
            except Exception as exc:  # noqa: BLE001
                applied = False
                log.exception("Could not apply settings live")
                messagebox.showwarning(
                    "Saved",
                    f"Saved, but applying live failed:\n{exc}\n\nRestart UPSGuard.",
                    parent=root,
                )
        else:
            # This process only shows the window; the tray app is the one that
            # must pick the file up.
            try:
                paths.RUNTIME_DIR.mkdir(parents=True, exist_ok=True)
                paths.RELOAD_FILE.write_text(
                    time.strftime("%Y-%m-%dT%H:%M:%S"), encoding="utf-8"
                )
            except OSError as exc:
                log.warning("Could not ask the running app to reload: %s", exc)
        if close:
            root.destroy()
        else:
            status_var.set(
                "Saved and applied just now." if applied else "Saved - restart to apply."
            )
        return True

    # ===================================================================== #
    # Buttons / tests
    # ===================================================================== #
    def check_now() -> None:
        check_button.configure(state="disabled")
        check_status.set("Probing ...")

        hosts = current_hosts()
        name_map = {
            (row["mac"] or row["host"]): row["name"]
            for row in name_rows
            if str(row["name"] or "").strip()
        }
        known_macs = {row["host"]: row["mac"] for row in name_rows if row["mac"]}

        def work() -> None:
            try:
                group = probe.probe_group(
                    hosts=hosts,
                    ports=plug.get("ports") or [80, 443],
                    timeout=max(0.5, min(10.0, _float(timeout_var, 1.5))),
                    ping_enabled=bool(ping_var.get()),
                    expected_mac=mac_var.get().strip() or None,
                    detailed=True,
                    labels=name_map,
                    macs=known_macs,
                )
                text = (
                    ("ONLINE - mains power present\n" if group.reachable else "DOWN - mains power lost\n")
                    + "\n".join(group.describe_lines())
                )
            except Exception as exc:  # noqa: BLE001
                group = None
                text = f"Probe failed: {exc}"

            def apply() -> None:
                if group is not None:
                    learned = plug.setdefault("macs", {})
                    for result in group.results:
                        mac = probe.normalise_mac(result.mac)
                        if result.host and mac:
                            learned[result.host] = mac
                    fill_names(keep=True)
                check_status.set(text)
                check_button.configure(state="normal")

            root.after(0, apply)

        threading.Thread(target=work, daemon=True, name="settings-probe").start()

    check_button.configure(command=check_now)

    def test_alert() -> None:
        import desktop_alert

        desktop_alert.show(
            time.time() + 8,
            title="Test: mains power lost",
            message="This is the alert you will see during an outage.",
            countdown=False,
        )
        threading.Timer(9.0, desktop_alert.hide).start()

    def test_notify() -> None:
        import notify_channels

        new = collect()
        dispatcher = notify_channels.Dispatcher(new)
        if not dispatcher.active:
            messagebox.showinfo(
                "No channels enabled",
                "Enable Telegram, ntfy, a webhook or email first.",
                parent=root,
            )
            return
        status_var.set("Sending a test alert ...")
        root.update_idletasks()
        dispatcher.send(
            notify_channels.Alert(
                title="UPSGuard test alert",
                message=f"{paths.APP_NAME} settings are working on {os.environ.get('COMPUTERNAME', 'this PC')}.",
                severity="info",
                event="test",
            ),
            wait=True,
        )
        status_var.set(f"Test alert sent via {', '.join(c.name for c in dispatcher.channels)}.")

    footer = ttk.Frame(root, padding=(14, 8, 14, 12))
    footer.pack(fill="x")
    ttk.Label(footer, textvariable=status_var, style="Status.TLabel", anchor="w").pack(
        side="left", fill="x", expand=True
    )
    ttk.Button(footer, text="Close", command=root.destroy).pack(side="right")
    ttk.Button(footer, text="Save", command=save).pack(side="right", padx=(0, 8))
    ttk.Button(footer, text="Test notification", command=test_notify).pack(
        side="right", padx=(0, 8)
    )
    ttk.Button(footer, text="Test alert", command=test_alert).pack(
        side="right", padx=(0, 8)
    )

    root.bind("<Escape>", lambda _event: root.destroy())
    root.protocol("WM_DELETE_WINDOW", root.destroy)

    root.update_idletasks()
    root.lift()
    root.after(250, lambda: root.attributes("-topmost", False))
    try:
        root.mainloop()
    except Exception:  # noqa: BLE001
        log.exception("Settings window crashed")
    finally:
        with _WINDOW_LOCK:
            if _WINDOW_ROOT is root:
                _WINDOW_ROOT = None
            _WINDOW_STARTING = False
        _release_window_mutex()
        try:
            viewer.stop()
        except tk.TclError:
            pass
