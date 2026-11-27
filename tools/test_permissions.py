"""Tests for the Telegram rights catalog, presets and aliases.

    python tools/test_permissions.py
"""

from __future__ import annotations

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

import permissions  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


print("catalog")
check("ten rights", len(permissions.CATALOG), 10)
check("order matches the catalog", permissions.ORDER, tuple(permissions.CATALOG))
check("all is every right", permissions.ALL == frozenset(permissions.CATALOG))
check("every command maps to a real right", all(v in permissions.ALL for v in permissions.COMMANDS.values()))
check("every action maps to a real right", all(v in permissions.ALL for v in permissions.ACTIONS.values()))

print("\npresets and aliases (the power collision regression)")
check("viewer is view-only", permissions.PRESETS["viewer"], frozenset({"view"}))
check(
    "operator can view, alarm and sessions",
    {"view", "alarm", "sessions"} <= set(permissions.PRESETS["operator"]),
)
check("operator can switch audio", "audio" in permissions.PRESETS["operator"])
check("poweruser can switch audio", "audio" in permissions.PRESETS["poweruser"])
check("poweruser does not include exec", "exec" not in permissions.PRESETS["poweruser"])
check("poweruser includes power", "power" in permissions.PRESETS["poweruser"])
check("all includes exec", "exec" in permissions.PRESETS["all"])
check("'power' is a right, not a preset", "power" in permissions.CATALOG and "power" not in permissions.PRESETS)

check("shutdown aliases to power", permissions.normalize("shutdown"), frozenset({"power"}))
check("read aliases to view", permissions.normalize("read"), frozenset({"view"}))
check("shell aliases to exec", permissions.normalize("shell"), frozenset({"exec"}))
check("sound aliases to audio", permissions.normalize("sound"), frozenset({"audio"}))
check("a preset expands", permissions.normalize("viewer"), frozenset({"view"}))
check(
    "mixed words and presets combine",
    permissions.normalize("viewer, power"),
    frozenset({"view", "power"}),
)
check("case and commas are ignored", permissions.normalize("VIEW,  Alarm"), frozenset({"view", "alarm"}))
check("unknown words are reported", permissions.unknown("view nonsense"), ["nonsense"])
check("a known preset is not unknown", permissions.unknown("operator"), [])
check("nested lists are flattened", permissions.normalize([["view"], ["power"]]), frozenset({"view", "power"}))
check("a perms dict is accepted", permissions.normalize({"perms": ["view", "alarm"]}), frozenset({"view", "alarm"}))

print("\nsummaries")
check("summary is in catalog order", permissions.summary({"power", "view"}), "view, power")
check("empty summary", permissions.summary(set()), "no rights")
check("everything check", permissions.is_everything(permissions.ALL), True)
check("not everything", permissions.is_everything({"view"}), False)
check("denied names the right", "power" in permissions.denied("power"))
check("denied explains the right", "shut down" in permissions.denied("power"))

print()
if failures:
    print(f"{len(failures)} permission test(s) failed")
    raise SystemExit(1)
print("all permission tests passed")
