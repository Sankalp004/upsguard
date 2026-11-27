"""Tests for /audio: device parsing, name resolution and bot replies.

    python tools/test_audio.py
"""

from __future__ import annotations

import logging
import sys
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import audio  # noqa: E402
import permissions  # noqa: E402
import remote_commands  # noqa: E402

logging.disable(logging.CRITICAL)

failures: list[str] = []


def check(label: str, actual, expected=True) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


def device(
    name: str,
    desc: str = "",
    *,
    virtual: bool = False,
    current: bool = False,
    index: int = 1,
) -> audio.Device:
    return audio.Device(
        id=f"{{0.0.0.00000000}}.{{{index:08d}-0000-0000-0000-000000000000}}",
        name=name,
        desc=desc,
        label=f"{name} [{desc}]" if desc else name,
        virtual=virtual,
        current=current,
    )


TRIBIT = device("Speakers", "Tribit XSound", index=1)
REALTEK = device("Speakers", "Realtek High Definition Audio", index=2)
STEAM = device("Speakers", "Steam Streaming Speakers", virtual=True, index=3)


def _catch(fn, *args):
    try:
        return fn(*args)
    except Exception as exc:  # noqa: BLE001 - the tests assert on the type
        return exc

print("resolve")
check("by list number", audio.resolve((TRIBIT, REALTEK, STEAM), "1"), TRIBIT)
check("number out of range is an error", isinstance(_err := _catch(audio.resolve, (TRIBIT,), "9"), audio.AudioError))
check("'local' prefers the real device", audio.resolve((STEAM, TRIBIT), "local"), TRIBIT)
check("'local' skips virtual endpoints", audio.resolve((STEAM, REALTEK), "local"), REALTEK)
check("'stream' finds Steam", audio.resolve((TRIBIT, STEAM), "stream"), STEAM)
check("name fragment", audio.resolve((TRIBIT, STEAM), "tribit"), TRIBIT)
check("exact name wins over a substring", audio.resolve((TRIBIT, REALTEK), "Realtek High Definition Audio"), REALTEK)

try:
    audio.resolve((STEAM,), "local")
except audio.AudioError as exc:
    check("no real device explains what to do", "Bluetooth speaker" in str(exc))
else:
    check("no real device explains what to do", False)

try:
    audio.resolve((STEAM,), "stream")
except audio.AudioError:
    check("stream missing is reported", False)
else:
    check("stream missing is reported", True)

ambiguous = (
    device("Speakers", "Realtek HD Audio", index=4),
    device("Speakers", "USB HD Audio", index=5),
)
try:
    audio.resolve(ambiguous, "hd")
except audio.AmbiguousDevice as exc:
    check("ambiguous name lists the matches", len(exc.matches), 2)
else:
    check("ambiguous name lists the matches", False)

try:
    audio.resolve((TRIBIT,), "nonsense")
except audio.AudioError as exc:
    check("unknown name is reported", "nonsense" in str(exc))
else:
    check("unknown name is reported", False)


print("\nbot replies")


class FakeMonitor:
    state = "online"
    paused = False
    deadline = None
    last_probe = None
    delay = 600
    dry_run = False
    timer_enabled = True
    dnd: dict = {}
    readonly = False

    def __init__(self) -> None:
        self.user_rights = {1: set(permissions.ALL), 2: {"view"}}

    def remember_user_name(self, *_args) -> None:
        pass

    def dnd_text(self) -> str:
        return "Quiet hours off\nAlarm is on"


def router(user_id: int = 1) -> remote_commands.RemoteCommands:
    monitor = FakeMonitor()
    rc = remote_commands.RemoteCommands(monitor)
    rc.handle(
        "/help",
        perms=frozenset(monitor.user_rights[user_id]),
        admin=user_id == 1,
        owner=user_id == 1,
        sender_id=user_id,
    )
    return rc


with mock.patch.object(audio, "snapshot", return_value=(TRIBIT, STEAM)):
    listing = router().handle("/audio").text
check("list shows the current device", "Tribit XSound" in listing)
check("list flags the virtual endpoint", "virtual / remote" in listing)
check("list numbers devices", "1. Speakers [Tribit XSound]" in listing)
check("list offers the switch hint", "/audio N" in listing)

with mock.patch.object(audio, "snapshot", return_value=(TRIBIT, STEAM)), mock.patch.object(
    audio, "set_default", return_value=(3, (TRIBIT, STEAM), TRIBIT.label)
) as setter:
    reply = router().handle("/audio 1").text
check("a number switches the device", setter.call_args[0][0], TRIBIT.id)
check("all three roles are reported", "All three roles" in reply)
check("the switched device is named", "Tribit XSound" in reply)

with mock.patch.object(audio, "snapshot", return_value=(STEAM,)):
    reply = router().handle("/audio local").text
check("only-virtual state explains the fix", "Bluetooth speaker" in reply)

with mock.patch.object(audio, "snapshot", return_value=(TRIBIT, STEAM)), mock.patch.object(
    audio, "set_default", return_value=(1, (TRIBIT, STEAM), TRIBIT.label)
):
    reply = router().handle("/audio 1").text
check("a partial role change is called out", "Only 1/3 roles" in reply)

with mock.patch.object(audio, "snapshot", side_effect=audio.AudioError("helper missing")):
    reply = router().handle("/audio").text
check("helper errors are shown, not raised", "helper missing" in reply)

with mock.patch.object(audio, "snapshot", return_value=(TRIBIT,)):
    denied = router(2).handle(
        "/audio",
        perms=frozenset({"view"}),
        admin=False,
        owner=False,
        sender_id=2,
    ).text
check("a viewer without the audio right is denied", "audio" in denied.lower() and "right" in denied.lower())

with mock.patch.object(audio, "snapshot", return_value=(TRIBIT,)):
    buttons = router().handle("/menu").buttons or []
flat = [target for row in buttons for _, target in row]
check("the menu exposes the audio tile", "menu:audio" in flat)

print()
if failures:
    print(f"{len(failures)} audio test(s) failed")
    raise SystemExit(1)
print("all audio tests passed")
