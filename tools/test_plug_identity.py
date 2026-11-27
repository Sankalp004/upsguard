"""Plug identity tests: names follow the MAC, not the DHCP address.

    python tools/test_plug_identity.py
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
from pathlib import Path

SANDBOX = Path(tempfile.mkdtemp(prefix="upsguard-identity-"))
os.environ["UPSGUARD_DATA"] = str(SANDBOX)
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths  # noqa: E402
import probe  # noqa: E402
import upsguard  # noqa: E402

PRIMARY_MAC = "60:15:6f:28:36:3f"
EXTRA_MAC = "d4:d6:df:bf:45:6b"

failures: list[str] = []


def check(label: str, actual, expected) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


def group(host: str, mac: str) -> probe.GroupResult:
    return probe.GroupResult(
        [probe.ProbeResult(host=host, reachable=True, mac=mac)],
        {"192.168.1.2": "old address name"},
    )


def main() -> int:
    paths.ensure_dirs()
    cfg = json.loads((Path(__file__).resolve().parents[1] / "config.json").read_text(encoding="utf-8"))
    cfg["plug"].update(
        host="192.168.1.2",
        extra_hosts=["192.168.1.3"],
        mac=PRIMARY_MAC,
        labels={"192.168.1.2": "Desk"},
        macs={},
    )
    monitor = upsguard.Monitor(cfg)
    monitor.config_path = SANDBOX / "config.json"

    print("name lookup")
    result = probe.GroupResult(
        [probe.ProbeResult(host="192.168.1.9", reachable=True, mac=PRIMARY_MAC)],
        {PRIMARY_MAC: "Desk plug"},
    )
    check("MAC-keyed name follows the device", result.name_for("192.168.1.9"), "Desk plug")
    legacy = probe.GroupResult(
        [probe.ProbeResult(host="192.168.1.2", reachable=True)],
        {"192.168.1.2": "Legacy"},
    )
    check("address-keyed names still work", legacy.name_for("192.168.1.2"), "Legacy")

    print("\nlearning the hardware")
    monitor._learn_plug_identity(group("192.168.1.2", PRIMARY_MAC))
    check("MAC remembered", monitor.plug["macs"]["192.168.1.2"], PRIMARY_MAC)
    check("legacy name moved to the MAC", monitor.plug["labels"].get(PRIMARY_MAC), "Desk")
    check("legacy address key removed", "192.168.1.2" in monitor.plug["labels"], False)
    entries = monitor.plug_entries()
    check("entry carries the MAC", entries[0][3], PRIMARY_MAC)
    check("entry shows the name", entries[0][2], "Desk")

    print("\nrenaming")
    ok, _ = monitor.rename_plug("2", "Rack")
    check("rename succeeded", ok, True)
    check("extra name stored on its MAC", monitor.plug["labels"].get(EXTRA_MAC), None)
    monitor._learn_plug_identity(group("192.168.1.3", EXTRA_MAC))
    ok, _ = monitor.rename_plug("Rack", "Rack plug")
    check("rename by current name", monitor.plug["labels"].get(EXTRA_MAC), "Rack plug")
    check("address key not used", "192.168.1.3" in monitor.plug["labels"], False)

    print("\nDHCP address change")
    monitor.plug["macs"] = {"192.168.1.2": PRIMARY_MAC, "192.168.1.3": EXTRA_MAC}
    monitor.plug["host"] = "192.168.1.2"
    monitor.plug["extra_hosts"] = ["192.168.1.3"]
    original = probe.find_by_mac
    probe.find_by_mac = lambda macs, ports=None, timeout=0.5: {  # type: ignore[assignment]
        EXTRA_MAC: {"ip": "192.168.1.44", "mac": EXTRA_MAC}
    }
    try:
        changed = monitor.follow_moved_plugs()
    finally:
        probe.find_by_mac = original  # type: ignore[assignment]
    check("change detected", changed, True)
    check("new address adopted", monitor.plug["extra_hosts"], ["192.168.1.44"])
    check("MAC follows the new address", monitor.plug["macs"].get("192.168.1.44"), EXTRA_MAC)
    check("stale address forgets its MAC", "192.168.1.3" in monitor.plug["macs"], False)
    check("name still resolves", monitor.plug_label("192.168.1.44"), "Rack plug")
    saved = json.loads(monitor.config_path.read_text(encoding="utf-8"))
    check("change persisted", saved["plug"]["extra_hosts"], ["192.168.1.44"])

    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all plug-identity tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
