"""Read-only Telegram bot status (does not consume updates).

    python tools/tg_status.py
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
    token = config["notify"]["channels"]["telegram"]["bot_token"]
    api = f"https://api.telegram.org/bot{token}"

    try:
        me = notify_channels._get_json(f"{api}/getMe", timeout=20)["result"]  # noqa: SLF001
        print(f"bot      : @{me.get('username')}")
        print(f"privacy  : can_read_all_group_messages={me.get('can_read_all_group_messages')}")
    except Exception as exc:  # noqa: BLE001
        print(f"getMe failed: {type(exc).__name__}: {exc}")

    try:
        info = notify_channels._get_json(f"{api}/getWebhookInfo", timeout=20)["result"]  # noqa: SLF001
        print(f"webhook  : {info.get('url') or '(none - long polling)'}")
        print(f"pending  : {info.get('pending_update_count')}")
        print(f"last err : {info.get('last_error_message') or '(none)'}")
        print(f"last err : {info.get('last_error_date')}")
    except Exception as exc:  # noqa: BLE001
        print(f"getWebhookInfo failed: {type(exc).__name__}: {exc}")

    if "--peek" in sys.argv:
        import urllib.error

        try:
            data = notify_channels._get_json(f"{api}/getUpdates?offset=-1&timeout=0", timeout=20)  # noqa: SLF001
            updates = data.get("result") or []
            print(f"peek     : last update id {updates[-1].get('update_id') if updates else '(none)'}")
            if updates:
                print("           " + json.dumps(updates[-1])[:400])
        except urllib.error.HTTPError as exc:
            print(f"peek     : HTTP {exc.code} {exc.reason}")
            if exc.code == 409:
                print("           -> UPSGuard is long-polling right now (one consumer only)")
        except Exception as exc:  # noqa: BLE001
            print(f"peek     : {type(exc).__name__}: {exc}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
