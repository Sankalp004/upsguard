"""Switch the Windows default playback device from the Telegram bot.

Steam Remote Play makes its virtual "Steam Streaming Speakers" the default while
a stream runs and normally restores the previous device afterwards. A killed or
crashed stream can leave the virtual sink in place, after which all local audio
goes to a device that only feeds a remote client.

This module talks to the Windows Core Audio COM API directly - the same
``IMMDeviceEnumerator`` / ``IPolicyConfig`` path the Sound panel uses. There is
no PowerShell helper, no child process and no extra download: listing and
switching happen inside this process.

It only lists and switches on request - it deliberately starts no watcher.
"""

from __future__ import annotations

import ctypes
import logging
import re
import sys
import uuid
from contextlib import contextmanager
from ctypes import (
    POINTER,
    Structure,
    byref,
    c_int,
    c_long,
    c_uint,
    c_ulong,
    c_void_p,
    c_wchar_p,
)
from dataclasses import dataclass

log = logging.getLogger("upsguard")

IS_WINDOWS = sys.platform == "win32"

# COM constants (mmdeviceapi.h / functiondiscoverykeys_devpkey.h).
CLSCTX_ALL = 0x17
COINIT_APARTMENTTHREADED = 0x2
DEVICE_STATE_ACTIVE = 0x1
E_RENDER = 0
ROLES = (0, 1, 2)  # console, multimedia, communications
RPC_E_CHANGED_MODE = 0x80010106

CLSID_MMDeviceEnumerator = "{BCDE0395-E52F-467C-8E3D-C4579291692E}"
IID_IMMDeviceEnumerator = "{A95664D2-9614-4F35-A746-DE8DB63617E6}"

# Two generations of the undocumented default-endpoint interface. Windows has
# shipped the Vista one for a long time; the newer one is the fallback.
POLICY_CONFIGS = (
    (
        "{294935CE-F637-4E7C-A41B-AB255460B862}",
        "{568B9108-44BF-40B4-9006-86AFE5B5A620}",
        12,
    ),
    (
        "{870AF99C-171D-4F9E-AF0D-E63DF40C2BC9}",
        "{F8679F50-850C-4077-B091-95D7C8FBD29B}",
        13,
    ),
)

# "local" means something a person in the room can hear. The order follows the
# machine's usual devices; the first active one wins.
LOCAL_PREFERENCE = (
    "tribit",
    "realtek",
    "nvidia high definition",
    "headphones",
    "speakers",
)
STREAM_HINTS = ("steam streaming",)


class AudioError(RuntimeError):
    """Something the user can act on: no device, audio service, and so on."""


class AmbiguousDevice(AudioError):
    """A name matched more than one active endpoint."""

    def __init__(self, query: str, matches: tuple["Device", ...]) -> None:
        self.query = query
        self.matches = matches
        super().__init__(f'more than one device matches "{query}"')


@dataclass(frozen=True)
class Device:
    id: str
    name: str
    desc: str
    label: str
    virtual: bool
    current: bool


# -- COM plumbing ----------------------------------------------------------- #

if IS_WINDOWS:
    _ole32 = ctypes.WinDLL("ole32")
    _ole32.CoInitializeEx.argtypes = [c_void_p, c_ulong]
    _ole32.CoInitializeEx.restype = c_long
    _ole32.CoUninitialize.argtypes = []
    _ole32.CoUninitialize.restype = None
    _ole32.CoCreateInstance.argtypes = [
        c_void_p,
        c_void_p,
        c_uint,
        c_void_p,
        POINTER(c_void_p),
    ]
    _ole32.CoCreateInstance.restype = c_long
    _ole32.CoTaskMemFree.argtypes = [c_void_p]
    _ole32.CoTaskMemFree.restype = None
else:  # pragma: no cover - the app only runs on Windows
    _ole32 = None


class _GUID(Structure):
    _fields_ = [("data", ctypes.c_ubyte * 16)]

    def __init__(self, text: str) -> None:
        super().__init__()
        for index, byte in enumerate(uuid.UUID(text).bytes_le):
            self.data[index] = byte


def _vtable(pointer: c_void_p, index: int, restype, argtypes, *args):
    """Call COM method ``index`` through the object's vtable."""
    table = ctypes.cast(pointer, POINTER(POINTER(c_void_p)))[0]
    proto = ctypes.WINFUNCTYPE(restype, c_void_p, *argtypes)
    return proto(table[index])(pointer, *args)


def _release(pointer: c_void_p) -> None:
    if pointer and pointer.value:
        try:
            _vtable(pointer, 2, c_ulong)
        except Exception:  # noqa: BLE001 - releasing must never mask the real error
            log.debug("Could not release an audio COM object", exc_info=True)


def _create(class_id: str, interface_id: str) -> c_void_p | None:
    instance = c_void_p()
    clsid = _GUID(class_id)
    iid = _GUID(interface_id)
    hresult = _ole32.CoCreateInstance(
        byref(clsid), None, CLSCTX_ALL, byref(iid), byref(instance)
    )
    if hresult != 0 or not instance.value:
        return None
    return instance


@contextmanager
def _com():
    """Initialise COM on this thread for the duration of one operation."""
    if not IS_WINDOWS:
        raise AudioError("audio switching is only available on Windows")
    hresult = _ole32.CoInitializeEx(None, COINIT_APARTMENTTHREADED)
    uninit = hresult in (0, 1)
    if hresult != 0 and (hresult & 0xFFFFFFFF) != RPC_E_CHANGED_MODE:
        raise AudioError(
            "could not start the Windows audio service "
            f"(0x{hresult & 0xFFFFFFFF:08X})"
        )
    try:
        yield
    finally:
        if uninit:
            _ole32.CoUninitialize()


def _enumerator() -> c_void_p:
    instance = _create(CLSID_MMDeviceEnumerator, IID_IMMDeviceEnumerator)
    if instance is None:
        raise AudioError("could not open the Windows audio device list")
    return instance


def _device_id(device: c_void_p) -> str:
    out = c_wchar_p()
    hresult = _vtable(device, 5, c_long, [POINTER(c_wchar_p)], byref(out))
    if hresult != 0 or not out.value:
        return ""
    try:
        return out.value
    finally:
        _ole32.CoTaskMemFree(ctypes.cast(out, c_void_p))


def _active_ids() -> list[str]:
    enumerator = _enumerator()
    collection = c_void_p()
    try:
        hresult = _vtable(
            enumerator,
            3,
            c_long,
            [c_int, c_uint, POINTER(c_void_p)],
            E_RENDER,
            DEVICE_STATE_ACTIVE,
            byref(collection),
        )
        if hresult != 0 or not collection.value:
            raise AudioError("could not list the Windows playback devices")
        count = c_uint()
        _vtable(collection, 3, c_long, [POINTER(c_uint)], byref(count))
        result: list[str] = []
        for index in range(count.value):
            device = c_void_p()
            hresult = _vtable(
                collection,
                4,
                c_long,
                [c_uint, POINTER(c_void_p)],
                index,
                byref(device),
            )
            if hresult != 0 or not device.value:
                continue
            try:
                device_id = _device_id(device)
            finally:
                _release(device)
            if device_id:
                result.append(device_id)
        return result
    finally:
        _release(collection)
        _release(enumerator)


def _default_id(role: int) -> str:
    enumerator = _enumerator()
    device = c_void_p()
    try:
        hresult = _vtable(
            enumerator,
            4,
            c_long,
            [c_int, c_int, POINTER(c_void_p)],
            E_RENDER,
            role,
            byref(device),
        )
        if hresult != 0 or not device.value:
            return ""
        return _device_id(device)
    finally:
        _release(device)
        _release(enumerator)


def _set_default_id(device_id: str, role: int) -> bool:
    for class_id, interface_id, method in POLICY_CONFIGS:
        policy = _create(class_id, interface_id)
        if policy is None:
            continue
        try:
            hresult = _vtable(policy, method, c_long, [c_wchar_p, c_int], device_id, role)
            if hresult == 0:
                return True
        except Exception:  # noqa: BLE001 - try the other interface generation
            log.debug("IPolicyConfig call failed, trying the next one", exc_info=True)
        finally:
            _release(policy)
    return False


# -- friendly names --------------------------------------------------------- #

# Endpoint ids look like "{0.0.0.00000000}.{5f2d...}". The trailing GUID names
# the registry key that holds the Sound panel's labels.
_ENDPOINT_GUID = re.compile(r"\{([0-9a-fA-F-]{36})\}\s*$")
_NAME_KEY = "{a45c254e-df1c-4efd-8020-67d146a850e0},2"
_DESC_KEY = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6"


def _labels(device_id: str) -> tuple[str, str]:
    match = _ENDPOINT_GUID.search(device_id)
    if not match:
        return "", ""
    import winreg

    path = (
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render"
        rf"\{{{match.group(1)}}}\Properties"
    )
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, path) as key:
            name = winreg.QueryValueEx(key, _NAME_KEY)[0]
            desc = winreg.QueryValueEx(key, _DESC_KEY)[0]
    except OSError:
        return "", ""
    return str(name or ""), str(desc or "")


def _device(device_id: str, current_id: str) -> Device:
    name, desc = _labels(device_id)
    label = f"{name} [{desc}]" if name and desc else (name or desc or device_id)
    text = f"{name} {desc}".lower()
    return Device(
        id=device_id,
        name=name,
        desc=desc,
        label=label,
        virtual=any(hint in text for hint in STREAM_HINTS),
        current=bool(current_id) and device_id.lower() == current_id.lower(),
    )


# -- public API ------------------------------------------------------------- #

def available() -> bool:
    """True when this build can switch audio (Windows with Core Audio)."""
    return IS_WINDOWS


def snapshot() -> tuple[Device, ...]:
    """List the active playback endpoints and mark the current default."""
    with _com():
        current = _default_id(0)
        return tuple(_device(device_id, current) for device_id in _active_ids())


def set_default(device_id: str) -> tuple[int, tuple[Device, ...], str]:
    """Set the endpoint for all three roles. Returns (roles changed, devices, label)."""
    if not device_id:
        raise AudioError("no playback device was selected")
    with _com():
        roles = sum(1 for role in ROLES if _set_default_id(device_id, role))
    devices = snapshot()
    label = next(
        (item.label for item in devices if item.id.lower() == device_id.lower()), ""
    )
    if not label:
        name, desc = _labels(device_id)
        label = f"{name} [{desc}]" if name and desc else (name or desc)
    return roles, devices, label


def _search_text(device: Device) -> str:
    return f"{device.name} {device.desc} {device.label}".lower()


def resolve(devices: tuple[Device, ...], query: str) -> Device:
    """Turn a number, "local", "stream" or a name fragment into one device."""
    text = (query or "").strip()
    key = text.lower()
    if not key:
        raise AudioError("say which device to use")
    if key.isdigit():
        index = int(key)
        if 1 <= index <= len(devices):
            return devices[index - 1]
        raise AudioError(f"there is no device {index}; send /audio to see the list")
    if key in {"local", "speaker", "speakers", "real", "pc"}:
        real = [d for d in devices if not d.virtual]
        if not real:
            raise AudioError(
                "no real speaker is connected - only the Steam virtual devices are "
                "active. Turn on the Bluetooth speaker (it powers down when idle) "
                "or plug in headphones, then send /audio again."
            )
        for wanted in LOCAL_PREFERENCE:
            for device in real:
                if wanted in _search_text(device):
                    return device
        return real[0]
    if key in {"stream", "steam", "remote"}:
        for device in devices:
            if any(hint in _search_text(device) for hint in STREAM_HINTS):
                return device
        raise AudioError("Steam Streaming Speakers are not active right now")
    matches = tuple(d for d in devices if key in _search_text(d))
    exact = tuple(
        d for d in matches if key in {d.name.lower(), d.label.lower(), d.desc.lower()}
    )
    if len(exact) == 1:
        return exact[0]
    if len(matches) == 1:
        return matches[0]
    if matches:
        raise AmbiguousDevice(text, matches)
    raise AudioError(f'no active playback device matches "{text}"')
