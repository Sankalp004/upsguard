"""Plain-text release notes sent once when the running version changes.

Kept dependency-free and short: the startup alert goes to Telegram as plain
text, and nobody wants a novel on their phone. Add a new version here when the
version in ``paths.APP_VERSION`` changes.
"""

from __future__ import annotations

RELEASES: dict[str, tuple[str, ...]] = {
    "1.2.3": (
        "New /audio command for streaming hosts: after a killed Steam Remote "
        "Play stream leaves the PC silent on its virtual speakers, list the "
        "playback devices and switch the default from Telegram.",
        "/audio N switches one device for Console, Multimedia and "
        "Communications; /audio local picks the first real speaker and "
        "/audio stream goes back to Steam Streaming Speakers. A menu tile and "
        "an 'audio' right (included in operator and poweruser) control access.",
        "It uses the Windows Core Audio API directly - no PowerShell helper and "
        "no background audio watcher. The switch only happens when you ask.",
    ),
    "1.2.2": (
        "Fixed the recurring \"schtasks.exe - Application Error "
        "(0xc0000142)\" popup: the tray menu asked Windows about four "
        "scheduled tasks every two seconds; it now uses a cached snapshot "
        "refreshed quietly in the background.",
        "UPSGuard now suppresses Windows loader error boxes for its helper "
        "processes, so a failed ping or schtasks check can no longer interrupt "
        "what you are doing.",
    ),
    "1.2.1": (
        "Fixed the sign-in handover: the tray now reliably sees and stops the "
        "pre-login monitor, so two watchers can no longer run at once.",
        "Windows process checks no longer use os.kill (signal 0 is Ctrl+C "
        "there, which made live processes look dead).",
        "Installing or removing the boot task clears a leftover SYSTEM monitor "
        "from an older build.",
    ),
    "1.2.0": (
        "Per-user Telegram rights: the owner decides who can view, alarm, "
        "power, run commands and more. Manage them with /users.",
        "Watches the plug before sign-in (UPSGuard-Boot) and hands over to the "
        "tray app at login, so an outage at the login screen still counts.",
        "Uninstall now removes every scheduled task, the Run key and the data "
        "folder; tools\\verify_cleanup.ps1 checks for leftovers.",
        "Fixes: nested rights lists, delay buttons treated as minutes, and "
        "the power preset/right name collision.",
    ),
}


def notes(version: str) -> list[str]:
    return list(RELEASES.get(version, ()))


def text(version: str) -> str:
    """A compact plain-text block, or an empty string when nothing is known."""
    lines = notes(version)
    if not lines:
        return ""
    return "\n".join(f"- {line}" for line in lines)
