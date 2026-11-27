"""Resolve Telegram user ids to human names.

Telegram only shows a numeric id in logs and config, which is useless when the
allow-list has more than one person in it. The Bot API can name an id with
``getChat`` - but only if that account has started a chat with the bot at least
once. When that fails the GUI keeps the id and shows ``(unknown)`` instead of
pretending.

Names are cached in ``notify.channels.telegram.names`` as ``{id: name}`` and are
also learned automatically from incoming messages, so a lookup is a convenience
rather than a requirement.
"""

from __future__ import annotations

import json
import urllib.error
import urllib.parse
import urllib.request

import http_client

USER_AGENT = "UPSGuard/1.0"


def name_from_user(user: dict | None) -> str:
    """'Ada Lovelace (@ada)' from a Telegram user/chat object."""
    user = user or {}
    parts = [
        str(user.get("first_name") or "").strip(),
        str(user.get("last_name") or "").strip(),
    ]
    name = " ".join(part for part in parts if part)
    username = str(user.get("username") or "").strip()
    if username:
        name = f"{name} (@{username})" if name else f"@{username}"
    if not name:
        name = str(user.get("title") or "").strip()
    return name


def fetch_chat_info(token: str, chat_id, timeout: float = 8.0) -> tuple[str, str]:
    """Return ``(name, error)`` for one Telegram chat/user id.

    ``error`` is empty on success. "Chat not found" simply means that account
    has never messaged the bot, so the name cannot be discovered yet.
    """
    token = str(token or "").strip()
    if not token:
        return "", "no bot token configured"
    if chat_id is None or str(chat_id).strip() == "":
        return "", "no user id"

    url = (
        f"https://api.telegram.org/bot{token}/getChat?"
        + urllib.parse.urlencode({"chat_id": str(chat_id).strip()})
    )
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    try:
        with http_client.open_request(request, timeout) as response:
            data = json.loads(response.read(100_000).decode("utf-8", "replace"))
    except urllib.error.HTTPError as exc:
        try:
            body = json.loads(exc.read(100_000).decode("utf-8", "replace"))
            message = str(body.get("description") or "")
        except Exception:  # noqa: BLE001 - the status code is enough
            message = ""
        return "", message or f"Telegram returned HTTP {exc.code}"
    except Exception as exc:  # noqa: BLE001 - offline, DNS, timeout
        return "", str(exc)

    if not data.get("ok"):
        return "", str(data.get("description") or "Telegram refused the lookup")
    result = data.get("result") or {}
    name = name_from_user(result)
    if not name:
        name = str(result.get("username") or result.get("title") or "").strip()
    return name, "" if name else "Telegram returned no name"
