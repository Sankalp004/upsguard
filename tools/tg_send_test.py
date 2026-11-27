"""Send one Telegram message through the exact code path the bot uses.

    set UPSGUARD_DATA=%LOCALAPPDATA%\\UPSGuard
    python tools/tg_send_test.py
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import notify_channels  # noqa: E402
import paths  # noqa: E402


def main() -> int:
    paths.ensure_dirs()
    config = json.loads(paths.CONFIG_FILE.read_text(encoding="utf-8"))
    tg = config["notify"]["channels"]["telegram"]
    print(f"chat_id : {tg.get('chat_id')!r}")
    print(f"enabled : {tg.get('enabled')}")
    print(f"token   : ...{str(tg.get('bot_token'))[-6:]}")

    channel = notify_channels.TelegramChannel(tg)
    text = "<b>Reply test</b>\nIf you can read this, command replies work."
    buttons = [[("Status", "menu:status"), ("Menu", "menu:menu")]]
    try:
        ok = channel.send_text(text, buttons)
        print(f"send_text -> {ok}")
    except Exception as exc:  # noqa: BLE001
        print(f"send_text raised: {type(exc).__name__}: {exc}")
        return 1
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
