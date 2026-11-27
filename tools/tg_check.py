"""Diagnose the Telegram channel: connectivity, bot identity, chats, test send.

    set UPSGUARD_DATA=%LOCALAPPDATA%\\UPSGuard
    python tools/tg_check.py
"""

from __future__ import annotations

import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import notify_channels  # noqa: E402
import paths  # noqa: E402


def main() -> int:
    paths.ensure_dirs()
    if not paths.CONFIG_FILE.exists():
        print(f"no config at {paths.CONFIG_FILE}")
        return 2
    config = json.loads(paths.CONFIG_FILE.read_text(encoding="utf-8"))
    telegram = (config.get("notify", {}).get("channels", {}).get("telegram") or {})
    token = telegram.get("bot_token") or ""
    if not token:
        print("notify.channels.telegram.bot_token is empty")
        return 2

    api = f"https://api.telegram.org/bot{token}"
    me = None
    for attempt in range(1, 4):
        try:
            me = notify_channels._get_json(f"{api}/getMe", timeout=15)["result"]  # noqa: SLF001
            print(f"getMe OK: @{me.get('username')} ({me.get('first_name')})")
            break
        except Exception as exc:  # noqa: BLE001
            print(f"getMe attempt {attempt} failed: {type(exc).__name__}: {exc}")
            time.sleep(3)
    if me is None:
        print("RESULT: the Telegram API is not reachable from this network.")
        return 1

    try:
        updates = notify_channels._get_json(f"{api}/getUpdates", timeout=20).get("result", [])  # noqa: SLF001
    except Exception as exc:  # noqa: BLE001
        print(f"getUpdates failed: {type(exc).__name__}: {exc}")
        updates = []

    chats: dict[int, str] = {}
    for update in updates:
        message = update.get("message") or update.get("channel_post") or {}
        chat = message.get("chat") or {}
        if chat.get("id") is not None:
            chats[int(chat["id"])] = str(
                chat.get("username") or chat.get("first_name") or chat.get("title") or ""
            )
    print(f"chats seen: {chats if chats else 'none - send /start to the bot first'}")

    chat_id = str(telegram.get("chat_id") or "").strip()
    if not chat_id:
        print("\nNo chat_id configured yet. Set notify.channels.telegram.chat_id.")
        return 0 if chats else 1

    channel = notify_channels.TelegramChannel(
        {"enabled": True, "bot_token": token, "chat_id": chat_id, "allow_cancel": True}
    )
    alert = notify_channels.Alert(
        title="UPSGuard test alert",
        message=f"{paths.APP_NAME} is wired up on this PC.",
        severity="info",
        event="test",
    )
    try:
        ok = channel.send(alert)
    except Exception as exc:  # noqa: BLE001
        print(f"send failed: {type(exc).__name__}: {exc}")
        return 1
    print("test message:", "delivered" if ok else "rejected by Telegram")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
