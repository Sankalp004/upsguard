"""Headless smoke tests for the settings window and the live log viewer.

Tk needs a desktop session, so the tests replace `mainloop` with a short
schedule: build the whole window, press Save, then close. That catches the
layout errors (duplicate grid options, bad row numbers) that only appear once
the widgets are created.

    python tools/test_ui.py
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import tkinter as tk
from pathlib import Path
from tkinter import ttk

SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-ui-"))
os.environ["UPSGUARD_DATA"] = str(SANDBOX)
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import autostart  # noqa: E402
import log_ui  # noqa: E402
import paths  # noqa: E402
import permissions  # noqa: E402
import settings_ui  # noqa: E402

failures: list[str] = []


def check(label: str, actual: bool) -> None:
    if actual:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}")
        failures.append(label)


def walk(widget):
    for child in widget.winfo_children():
        yield child
        yield from walk(child)


def press(root, text: str) -> bool:
    for widget in walk(root):
        if isinstance(widget, ttk.Button) and widget.cget("text") == text:
            widget.invoke()
            return True
    return False


def main() -> int:
    paths.ensure_dirs()
    config = json.loads((Path(__file__).resolve().parents[1] / "config.json").read_text(encoding="utf-8"))
    config["plug"].update(
        host="192.168.1.2",
        extra_hosts=[],
        mac="60:15:6f:28:36:3f",
        labels={"60:15:6f:28:36:3f": "Desk plug"},
        macs={"192.168.1.2": "60:15:6f:28:36:3f"},
    )
    config["notify"]["channels"]["telegram"].update(
        enabled=True,
        bot_token="123:test",
        chat_id="864105847",
        owner_id="864105847",
        allowed_users=["111", "222"],
        admins=["111"],
        names={"111": "Alice Example"},
    )
    target = SANDBOX / "config.json"

    # No real Run-key changes from a test.
    autostart.enable = lambda: None  # type: ignore[assignment]
    autostart.disable = lambda: None  # type: ignore[assignment]

    # The installed app may be running with its settings window open, which
    # owns the cross-process singleton mutex. This test only checks that the
    # layout builds and Save writes the right config, so skip the singleton.
    settings_ui._acquire_window_mutex = lambda: True  # type: ignore[assignment]
    settings_ui._release_window_mutex = lambda: None  # type: ignore[assignment]

    original = tk.Tk.mainloop
    result: dict[str, bool] = {}

    def fake_mainloop(self) -> None:
        def act() -> None:
            result["save"] = press(self, "Save")

        self.after(400, act)
        self.after(2200, self.destroy)
        original(self)

    tk.Tk.mainloop = fake_mainloop  # type: ignore[assignment]
    try:
        print("settings window")
        settings_ui._run(config, None, target)
        check("window built", bool(result.get("save")))
        saved = json.loads(target.read_text(encoding="utf-8"))
        check("config written", saved["plug"]["host"] == config["plug"]["host"])
        check(
            "plug name saved against the MAC",
            saved["plug"]["labels"].get("60:15:6f:28:36:3f") == "Desk plug",
        )
        check(
            "plug name not tied to the address",
            "192.168.1.2" not in saved["plug"]["labels"],
        )
        check(
            "learned MAC kept",
            saved["plug"]["macs"].get("192.168.1.2") == "60:15:6f:28:36:3f",
        )
        telegram_saved = saved["notify"]["channels"]["telegram"]
        check(
            "telegram users kept",
            set(telegram_saved.get("users") or {}) == {"111", "222"},
        )
        check(
            "legacy admin becomes every right",
            set(telegram_saved["users"]["111"]) == set(permissions.ALL),
        )
        check(
            "legacy allowed becomes view-only",
            telegram_saved["users"]["222"] == ["view"],
        )
        check(
            "owner is not listed",
            "864105847" not in telegram_saved["users"],
        )
        check(
            "legacy lists cleared after migration",
            telegram_saved["allowed_users"] == [] and telegram_saved["admins"] == [],
        )
        check(
            "telegram names kept",
            saved["notify"]["channels"]["telegram"]["names"]["111"] == "Alice Example",
        )
        check(
            "DND saved",
            saved["notify"]["dnd"]["start"] == "22:00"
            and saved["notify"]["dnd"]["end"] == "07:00",
        )
        check(
            "whole-LAN grace kept",
            saved["detection"]["lan_down_grace_seconds"] == config["detection"]["lan_down_grace_seconds"],
        )
        check(
            "cancel snooze kept",
            saved["detection"]["cancel_snooze_seconds"] == config["detection"]["cancel_snooze_seconds"],
        )
        check(
            "partial-coverage alert kept",
            saved["detection"]["partial_alert_seconds"] == config["detection"]["partial_alert_seconds"],
        )
        check("shutdown message setting kept", saved["notify"]["announce_shutdown"] is True)
        check("reload requested", paths.RELOAD_FILE.exists())
        check("new log level kept", "level" in saved.get("logging", {}))
    finally:
        tk.Tk.mainloop = original  # type: ignore[assignment]

    print("\nlog viewer")
    paths.LOG_DIR.mkdir(parents=True, exist_ok=True)
    paths.LOG_FILE.write_text(
        "2026-01-01 10:00:00 INFO    started\n"
        "2026-01-01 10:00:01 WARNING something odd\n"
        "2026-01-01 10:00:02 ERROR it broke\n",
        encoding="utf-8",
    )
    root = tk.Tk()
    root.withdraw()
    viewer = log_ui.LogViewer(root, paths.LOG_FILE)
    root.update()
    check("reads the log", len(viewer._lines) == 3)
    viewer._level.set("WARNING")
    viewer._rerender()
    rendered = [line for line in viewer.text.get("1.0", "end-1c").splitlines() if line]
    check("level filter hides INFO and ERROR", len(rendered) == 1)
    check("filter keeps WARNING", "WARNING" in rendered[0])
    viewer._paused = True
    root.after(700, root.destroy)
    root.mainloop()
    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all UI tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
