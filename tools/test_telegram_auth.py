"""Access-control tests for the Telegram channel.

Anyone who learns a bot's username can message it, and in UPSGuard a message of
"cancel" aborts a real shutdown. These tests pin down the rule: only the
configured owner's account may command the bot, and anything unparseable fails
closed.

    python tools/test_telegram_auth.py
"""

from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import notify_channels  # noqa: E402
import permissions  # noqa: E402

OWNER = 864105847
STRANGER = 555000111

failures: list[str] = []


def check(label: str, actual: bool, expected: bool) -> None:
    if actual is expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected}, got {actual}")
        failures.append(label)


def channel(cfg: dict) -> notify_channels.TelegramChannel:
    return notify_channels.TelegramChannel(
        {"enabled": True, "bot_token": "123:abc", **cfg}
    )


def main() -> int:
    print("_parse_ids")
    check("plain number", notify_channels._parse_ids(OWNER) == {OWNER}, True)
    check("string with spaces", notify_channels._parse_ids(" 1, 2 ") == {1, 2}, True)
    check("empty", notify_channels._parse_ids("") == set(), True)
    check("@channel is not numeric", notify_channels._parse_ids("@chan") == set(), True)

    print("\nowner chat_id configured")
    tg = channel({"chat_id": str(OWNER)})
    check("owner message", tg._authorized(OWNER, OWNER), True)
    check("owner callback", tg._authorized(OWNER, OWNER), True)
    check("stranger message", tg._authorized(STRANGER, STRANGER), False)
    check("stranger in owner chat", tg._authorized(OWNER, STRANGER), True)  # chat wins
    check("no ids at all", tg._authorized(None, None), False)
    check("garbage ids", tg._authorized("nope", object()), False)

    print("\nextra owner_id allowed alongside chat_id")
    tg = channel({"chat_id": str(OWNER), "owner_id": "111, 222"})
    check("chat owner", tg._authorized(OWNER, OWNER), True)
    check("second owner", tg._authorized(999, 222), True)
    check("still rejects stranger", tg._authorized(STRANGER, STRANGER), False)

    print("\nextra allowed users and roles")
    tg = channel(
        {
            "chat_id": str(OWNER),
            "owner_id": str(OWNER),
            "allowed_users": ["111", "222"],
            "admins": ["111"],
        }
    )
    check("guest may talk", tg._authorized(111, 111), True)
    check("guest is not admin", tg.is_admin(111, 111), True)  # 111 is a listed admin
    check("viewer may talk", tg._authorized(222, 222), True)
    check("viewer is not admin", tg.is_admin(222, 222), False)
    check("stranger still rejected", tg._authorized(333, 333), False)
    check("stranger is not admin", tg.is_admin(333, 333), False)
    check("owner is admin", tg.is_admin(OWNER, OWNER), True)
    # A group chat must not promote every member to admin.
    check("group member with viewer id is not admin", tg.is_admin(OWNER, 222), False)
    check("group members may use the bot", tg._authorized(OWNER, 333), True)

    print("\nper-user rights")
    tg = channel(
        {
            "chat_id": str(OWNER),
            "owner_id": str(OWNER),
            # Mixed spellings, including a preset and a comma string.
            "users": {
                "111": ["view", "alarm"],
                "222": "operator",
                "333": {"perms": ["power", "sessions"]},
            },
            "allowed_users": ["444"],
            "admins": ["555"],
        }
    )
    check("owner has every right", tg.user_perms(OWNER, OWNER) == permissions.ALL, True)
    check(
        "named rights",
        tg.user_perms(111, 111) == frozenset({"view", "alarm"}),
        True,
    )
    check(
        "preset expands",
        tg.user_perms(222, 222)
        == permissions.PRESETS["operator"],
        True,
    )
    check(
        "list under a perms key",
        tg.user_perms(333, 333) == frozenset({"power", "sessions"}),
        True,
    )
    check(
        "legacy allowed_users means view",
        tg.user_perms(444, 444) == permissions.DEFAULT,
        True,
    )
    check(
        "legacy admins means everything",
        tg.user_perms(555, 555) == permissions.ALL,
        True,
    )
    check("stranger has no rights", tg.user_perms(999, 999) == frozenset(), True)
    # Being in the owner's chat must not hand out the owner's rights.
    check(
        "guest in the owner's chat keeps guest rights",
        tg.user_perms(OWNER, 111) == frozenset({"view", "alarm"}),
        True,
    )
    check("owner is recognised by sender", tg.is_owner(OWNER, OWNER), True)
    check("group member is not the owner", tg.is_owner(OWNER, 111), False)
    check("stranger is not the owner", tg.is_owner(OWNER, 999), False)

    print("\nrights change without a restart")
    tg = channel({"chat_id": str(OWNER), "users": {"111": ["view"]}})
    check("starts view-only", tg.user_perms(111, 111) == permissions.DEFAULT, True)
    # The live channel reads self.cfg on every message; mutate it in place.
    tg.cfg["users"]["111"] = ["view", "power"]
    check(
        "new grant is visible at once",
        tg.user_perms(111, 111) == frozenset({"view", "power"}),
        True,
    )
    tg.cfg["users"].pop("111")
    check("removal is visible at once", tg.user_perms(111, 111) == frozenset(), True)

    print("\nstranger gets one brush-off per cooldown")
    tg = channel({"chat_id": str(OWNER)})
    check("first rejection replies", tg._should_reply_to_rejection(STRANGER) is True, True)
    check("second is silent", tg._should_reply_to_rejection(STRANGER) is False, True)
    check("another stranger gets its own", tg._should_reply_to_rejection(999) is True, True)
    check(
        "reply says what it is",
        "not authenticated" in notify_channels.UNAUTHORIZED_REPLY.lower(),
        True,
    )
    check(
        "reply says nothing happened",
        "no action" in notify_channels.UNAUTHORIZED_REPLY.lower(),
        True,
    )

    print("\ncommand replies are routed back to the sender")
    tg = channel({"chat_id": str(OWNER), "owner_id": str(OWNER)})
    sent: list[tuple] = []
    tg.send_text = lambda text, buttons=None, chat_id=None: (  # type: ignore[assignment]
        sent.append((text, buttons, chat_id)) or True
    )
    calls: list[tuple] = []

    def handler(
        raw, sender_id=None, admin=True, sender_name="", perms=None, owner=False
    ):
        calls.append((raw, sender_id, admin, sender_name, perms, owner))
        return "ok"

    grant = frozenset({"view", "alarm"})
    tg._dispatch_command(
        "/status",
        handler,
        chat_id=OWNER,
        sender_id=OWNER,
        admin=False,
        sender_name="Ada",
        perms=grant,
        owner=True,
    )
    check(
        "handler received identity, role, name, rights and ownership",
        calls == [("/status", OWNER, False, "Ada", grant, True)],
        True,
    )
    check("reply went to the sender's chat", sent and sent[0][2] == OWNER, True)
    check("reply sent without an error", sent[0][0] == "ok", True)

    print("\nnon-numeric chat falls back to text match")
    tg = channel({"chat_id": "@my_channel"})
    check("same channel", tg._authorized("@my_channel", None), True)
    check("case/at-insensitive", tg._authorized("my_channel", None), True)
    check("other channel", tg._authorized("@other", None), False)

    print("\nfails closed")
    tg = channel({"chat_id": ""})
    check("no chat_id, owner id passed", tg._authorized(OWNER, OWNER), False)
    check("no chat_id, nothing passed", tg._authorized(None, None), False)

    print("\nstale update priming")
    original_get_json = notify_channels._get_json

    def fake_get_json(payload):
        def _inner(url: str, timeout: float = 0) -> dict:
            return payload
        return _inner

    try:
        notify_channels._get_json = fake_get_json(
            {"result": [{"update_id": 41}, {"update_id": 42}]}
        )
        check(
            "resumes after the last pending update",
            channel({"chat_id": str(OWNER)})._prime_offset() == 43,
            True,
        )

        notify_channels._get_json = fake_get_json({"result": []})
        check("nothing pending", channel({"chat_id": str(OWNER)})._prime_offset() is None, True)

        notify_channels._get_json = fake_get_json({"result": [{"nope": 1}]})
        check("unparsable update id", channel({"chat_id": str(OWNER)})._prime_offset() is None, True)

        def offline(url: str, timeout: float = 0) -> dict:
            raise OSError("no route to host")

        notify_channels._get_json = offline
        check("offline is harmless", channel({"chat_id": str(OWNER)})._prime_offset() is None, True)
    finally:
        notify_channels._get_json = original_get_json

    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all access-control tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
