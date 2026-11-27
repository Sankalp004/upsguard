"""Per-user rights for the Telegram bot.

Only the owner (``telegram.chat_id`` / ``owner_id``) may add people or change
what they can do. Everyone else gets exactly the named rights below, stored in
``notify.channels.telegram.users``::

    "users": {
        "123456789": ["view", "alarm"],
        "987654321": ["view", "power", "sessions"]
    }

Older configs used ``allowed_users`` (view-only) and ``admins`` (everything).
Both are still honoured, so nothing breaks on upgrade; the settings window
rewrites them into ``users`` the next time it saves.

This module is deliberately dependency-free: both the Telegram channel and the
command router import it, and neither should drag the other in.
"""

from __future__ import annotations

from typing import Iterable

# Display order matters: the settings window and /users both read this order.
CATALOG: dict[str, str] = {
    "view": "status, plugs, last exit, menu and help",
    "alert": "show the full-screen warning on the PC (/alert)",
    "alarm": "silence the loud PC alarm, quiet hours (/dnd)",
    "policy": "auto-shutdown timer, delay, pause and resume",
    "power": "shut down, restart, sleep, hibernate, cancel",
    "sessions": "list terminal and RDP sessions (/sessions)",
    "remote": "disconnect RDP and repair stream helpers",
    "audio": "switch the PC's playback device (/audio)",
    "exec": "open /run shell sessions, read-only switch",
    "names": "rename plugs (/name)",
}

ORDER = tuple(CATALOG)
ALL = frozenset(CATALOG)
# What somebody gets when they are added without saying otherwise.
DEFAULT = frozenset({"view"})

# Slash commands, and the right each one needs. Anything not listed here (and
# not /users) is not a real command.
COMMANDS: dict[str, str] = {
    "status": "view",
    "plugs": "view",
    "last": "view",
    "menu": "view",
    "help": "view",
    "alert": "alert",
    "dnd": "alarm",
    "timer": "policy",
    "delay": "policy",
    "pause": "policy",
    "resume": "policy",
    "shutdown": "power",
    "restart": "power",
    "sleep": "power",
    "hibernate": "power",
    "cancel": "power",
    "sessions": "sessions",
    "rdp": "remote",
    "rdpfix": "remote",
    "streamfix": "remote",
    "audio": "audio",
    "run": "exec",
    "readonly": "exec",
    "name": "names",
}

# Inline buttons and confirmation callbacks. Kept separate from COMMANDS
# because the names differ (menu:dnd1h, cmd:yes:<token> with action rdp-fix).
ACTIONS: dict[str, str] = {
    "status": "view",
    "plugs": "view",
    "last": "view",
    "menu": "view",
    "help": "view",
    "alert": "alert",
    "dnd": "alarm",
    "dnd1h": "alarm",
    "dnd4h": "alarm",
    "dndalways": "alarm",
    "dndoff": "alarm",
    "dndschedule": "alarm",
    "timer": "policy",
    "delay": "policy",
    "pause": "policy",
    "resume": "policy",
    "shutdown": "power",
    "restart": "power",
    "sleep": "power",
    "hibernate": "power",
    "cancel": "power",
    "sessions": "sessions",
    "rdpdisc": "remote",
    "rdpfix": "remote",
    "streamfix": "remote",
    "disconnect-rdp": "remote",
    "rdp-fix": "remote",
    "audio": "audio",
    "audiolocal": "audio",
    "audiosteam": "audio",
    "readonly": "exec",
    "readonlyon": "exec",
    "readonlyoff": "exec",
    "exec": "exec",
    "name": "names",
}

# Presets keep /users short without hiding what they mean. "poweruser" is
# deliberately not called "power": that word is a real right, and a preset with
# the same name would make "/users deny power" grant almost everything.
PRESETS: dict[str, frozenset[str]] = {
    "viewer": DEFAULT,
    "operator": frozenset({"view", "alert", "alarm", "sessions", "remote", "audio"}),
    "poweruser": frozenset(
        {"view", "alert", "alarm", "policy", "power", "sessions", "remote", "audio", "names"}
    ),
    "all": ALL,
    "everything": ALL,
}

# Alias a few natural words to the right they should mean.
ALIASES: dict[str, str] = {
    "status": "view",
    "read": "view",
    "readonly": "exec",
    "shell": "exec",
    "alarms": "alarm",
    "shutdown": "power",
    "restart": "power",
    "timer": "policy",
    "delay": "policy",
    "dnd": "alarm",
    "rdp": "remote",
    "streamfix": "remote",
    "sound": "audio",
    "speaker": "audio",
    "speakers": "audio",
    "rename": "names",
    "names": "names",
}

OWNER_ONLY = (
    "<b>Only the owner can do that.</b>\n"
    "People and rights are managed by the owner of this PC."
)


def tokens(value) -> list[str]:
    """Split "power, alarm  exec" into words, dropping empties and case."""
    if value is None:
        return []
    if isinstance(value, str):
        parts: Iterable[str] = value.replace(",", " ").split()
    elif isinstance(value, dict):
        return tokens(value.get("perms"))
    else:
        try:
            items = list(value)
        except TypeError:
            return []
        # A nested list (["view", ["power"]]) is flattened.
        parts = []
        for item in items:
            if isinstance(item, (list, tuple, set, dict)):
                parts.extend(tokens(item))
            elif item is not None:
                parts.extend(tokens(str(item)))
    return [str(part).strip().lower() for part in parts if str(part).strip()]


def normalize(value) -> frozenset[str]:
    """Turn any accepted spelling into a set of real rights.

    Unknown words are ignored here; the command layer reports them instead, so
    a typo never silently grants nothing.
    """
    result: set[str] = set()
    for part in tokens(value):
        if part in PRESETS:
            result |= PRESETS[part]
        elif part in CATALOG:
            result.add(part)
        elif part in ALIASES:
            result.add(ALIASES[part])
    return frozenset(result)


def unknown(value) -> list[str]:
    """Words that do not name a right, a preset, or an alias."""
    bad = []
    for part in tokens(value):
        if part in PRESETS or part in CATALOG or part in ALIASES:
            continue
        bad.append(part)
    return bad


def summary(perms) -> str:
    """Compact, stable text for a rights set: "view, power"."""
    chosen = normalize(perms) if not isinstance(perms, frozenset) else perms
    names = [name for name in ORDER if name in chosen]
    return ", ".join(names) if names else "no rights"


def is_everything(perms) -> bool:
    return ALL <= set(perms or ())


def denied(required: str) -> str:
    what = CATALOG.get(required, required)
    return (
        f"<b>You do not have that right.</b>\n"
        f"It needs <b>{required}</b> - {what}.\n"
        "Ask the owner to grant it, or send /help for what you can do now."
    )


def rows() -> list[str]:
    """The catalog as chat lines, for /users rights."""
    return [
        f"<b>{name}</b> - {CATALOG[name]}"
        for name in ORDER
    ]
