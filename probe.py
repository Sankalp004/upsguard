"""Reachability probes used by UPSGuard.

The monitored smart plug is powered from the same AC circuit we care about, so
when mains power fails the plug itself loses power and drops off the network.
"Plug unreachable" is therefore the outage signal; the helpers in this module
exist to make that signal as trustworthy as possible (TCP + ICMP + optional MAC
identity, so a recycled DHCP lease cannot mask a real outage).
"""

from __future__ import annotations

import ipaddress
import re
import socket
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass, field

CREATE_NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0
_MAC_RE = re.compile(r"([0-9a-f]{2}(?:[:-][0-9a-f]{2}){5})", re.IGNORECASE)


def _run(cmd: list[str], timeout: float) -> subprocess.CompletedProcess | None:
    """Run a console tool without flashing a window, swallowing failures."""
    try:
        return subprocess.run(
            cmd,
            capture_output=True,
            timeout=timeout,
            creationflags=CREATE_NO_WINDOW,
        )
    except (OSError, subprocess.TimeoutExpired):
        return None


def tcp_open(host: str, port: int, timeout: float = 1.0) -> bool:
    """True if a TCP handshake with host:port completes."""
    try:
        with socket.create_connection((host, int(port)), timeout=timeout):
            return True
    except OSError:
        return False


def ping(host: str, timeout_ms: int = 1000) -> bool:
    """ICMP echo via the OS `ping` binary (works without admin rights)."""
    if sys.platform == "win32":
        cmd = ["ping", "-n", "1", "-w", str(timeout_ms), str(host)]
    else:
        cmd = ["ping", "-c", "1", "-W", str(max(1, timeout_ms // 1000)), str(host)]
    done = _run(cmd, timeout=timeout_ms / 1000.0 + 3.0)
    if done is None:
        return False
    if done.returncode == 0:
        return True
    out = (done.stdout or b"").decode("utf-8", "replace").lower()
    return "ttl=" in out


def arp_mac(host: str) -> str | None:
    """MAC currently bound to `host` in the local ARP/neighbour table."""
    if sys.platform == "win32":
        done = _run(["arp", "-a", str(host)], timeout=5)
    else:
        done = _run(["ip", "neigh", "show", str(host)], timeout=5)
    if done is None or done.returncode != 0:
        return None
    out = (done.stdout or b"").decode("utf-8", "replace")
    for line in out.splitlines():
        if str(host) in line:
            match = _MAC_RE.search(line)
            if match:
                return match.group(1).replace("-", ":").lower()
    return None


def normalise_mac(mac: str | None) -> str | None:
    if not mac:
        return None
    digits = re.sub(r"[^0-9a-f]", "", mac.lower())
    if len(digits) != 12:
        return None
    return ":".join(digits[i : i + 2] for i in range(0, 12, 2))


def http_identity(host: str, port: int = 80, timeout: float = 2.0) -> str:
    """Best-effort banner such as 'HTTP 403 Server: TP-LINK' for logging."""
    try:
        sock = socket.create_connection((host, int(port)), timeout=timeout)
    except OSError:
        return ""
    chunks: list[bytes] = []
    with sock:
        try:
            sock.sendall(
                (
                    f"GET / HTTP/1.1\r\nHost: {host}\r\n"
                    "User-Agent: upsguard\r\nConnection: close\r\n\r\n"
                ).encode("ascii", "ignore")
            )
            deadline = time.monotonic() + timeout
            total = 0
            while time.monotonic() < deadline and total < 4096:
                try:
                    data = sock.recv(2048)
                except OSError:
                    break
                if not data:
                    break
                chunks.append(data)
                total += len(data)
        except OSError:
            pass
    text = b"".join(chunks).decode("latin-1", "replace")
    if not text:
        return ""
    status = text.splitlines()[0].strip()
    server = ""
    match = re.search(r"(?im)^server:\s*(.+)$", text)
    if match:
        server = f"Server: {match.group(1).strip()}"
    label = " ".join(part for part in (status, server) if part)
    return label[:120]


@dataclass
class ProbeResult:
    host: str
    reachable: bool
    tcp_ports_open: list[int] = field(default_factory=list)
    ping_ok: bool = False
    mac: str | None = None
    identity: str = ""
    elapsed_ms: int = 0
    note: str = ""

    def describe(self) -> str:
        if self.reachable:
            bits = []
            if self.tcp_ports_open:
                bits.append("tcp " + ",".join(str(p) for p in self.tcp_ports_open))
            if self.ping_ok:
                bits.append("icmp")
            if self.mac:
                bits.append(f"mac {self.mac}")
            if self.identity:
                bits.append(self.identity)
            return f"UP ({', '.join(bits) or 'reachable'})"
        return f"DOWN{(' - ' + self.note) if self.note else ''}"


def probe_host(
    host: str,
    ports: list[int] | tuple[int, ...] = (80, 443),
    timeout: float = 1.5,
    ping_enabled: bool = True,
    expected_mac: str | None = None,
    detailed: bool = False,
) -> ProbeResult:
    """Check whether the plug at `host` is on the network right now."""
    started = time.monotonic()
    result = ProbeResult(host=host, reachable=False)

    if ping_enabled:
        result.ping_ok = ping(host, timeout_ms=max(200, int(timeout * 1000)))

    for port in ports or ():
        if tcp_open(host, port, timeout):
            result.tcp_ports_open.append(int(port))
            break

    result.mac = arp_mac(host) if (result.ping_ok or result.tcp_ports_open) else None

    if detailed and result.tcp_ports_open:
        result.identity = http_identity(host, result.tcp_ports_open[0], timeout=2.0)

    result.reachable = bool(result.tcp_ports_open) or result.ping_ok

    wanted = normalise_mac(expected_mac)
    if result.reachable and wanted and result.mac and result.mac != wanted:
        result.reachable = False
        result.note = (
            f"IP {host} answered from {result.mac}, expected {wanted} "
            "(lease reused, plug considered gone)"
        )

    result.elapsed_ms = int((time.monotonic() - started) * 1000)
    return result


@dataclass
class GroupResult:
    """Several mains-powered devices probed together.

    An outage is only declared when every device is unreachable, so one plug
    dropping off the WiFi can no longer trigger a shutdown.
    """

    results: list[ProbeResult] = field(default_factory=list)
    labels: dict[str, str] = field(default_factory=dict)

    @property
    def reachable(self) -> bool:
        return any(result.reachable for result in self.results)

    @property
    def elapsed_ms(self) -> int:
        return max((result.elapsed_ms for result in self.results), default=0)

    def label_for(self, result: ProbeResult) -> str | None:
        """Resolve a name by MAC first, then by address.

        Names are stored against the plug's MAC (``plug.labels``), so a DHCP
        lease change after a router reboot cannot attach a name to the wrong
        device. Address keys are still honoured for configs made before that.
        """
        mac = normalise_mac(result.mac)
        if mac and self.labels.get(mac):
            return self.labels[mac]
        return self.labels.get(result.host)

    def name_for(self, host: str) -> str:
        result = next((item for item in self.results if item.host == host), None)
        label = self.label_for(result) if result else None
        return label or self.labels.get(host) or host or "plug"

    def describe(self) -> str:
        """Compact form for logs: `UP (desk=up, rack=down)`."""
        if len(self.results) == 1:
            result = self.results[0]
            label = self.label_for(result)
            text = result.describe()
            return f"{label} ({result.host}) - {text}" if label else text
        parts = [
            f"{self.name_for(result.host)}={'up' if result.reachable else 'down'}"
            for result in self.results
        ]
        state = "UP" if self.reachable else "DOWN"
        return f"{state} ({', '.join(parts)})"

    def describe_lines(self) -> list[str]:
        """One line per device, for the phone: `desk (192.168.1.2) - up`."""
        return [
            f"{self.name_for(result.host)} ({result.host}) - "
            f"{'up' if result.reachable else 'DOWN'}"
            for result in self.results
        ]


def probe_group(
    hosts: list[str],
    ports: list[int] | tuple[int, ...] = (80, 443),
    timeout: float = 1.5,
    ping_enabled: bool = True,
    expected_mac: str | None = None,
    detailed: bool = False,
    labels: dict[str, str] | None = None,
    macs: dict[str, str] | None = None,
) -> GroupResult:
    """Probe every host in parallel; the group is up if any host answers."""
    labels = labels or {}
    macs = macs or {}
    hosts = [host for host in dict.fromkeys(hosts) if host]
    if not hosts:
        return GroupResult(
            [ProbeResult(host="", reachable=False, note="no hosts configured")], labels
        )
    if len(hosts) == 1:
        return GroupResult(
            [
                probe_host(
                    hosts[0],
                    ports,
                    timeout,
                    ping_enabled,
                    macs.get(hosts[0]) or expected_mac,
                    detailed,
                )
            ],
            labels,
        )

    with ThreadPoolExecutor(max_workers=min(8, len(hosts))) as pool:
        futures = {
            pool.submit(
                probe_host,
                host,
                ports,
                timeout,
                ping_enabled,
                macs.get(host) or (expected_mac if index == 0 else None),
                detailed,
            ): index
            for index, host in enumerate(hosts)
        }
        results: dict[int, ProbeResult] = {}
        for future, index in futures.items():
            try:
                results[index] = future.result()
            except Exception as exc:  # noqa: BLE001
                results[index] = ProbeResult(
                    host=hosts[index], reachable=False, note=f"probe error: {exc}"
                )
    ordered = [results[index] for index in sorted(results)]
    return GroupResult(ordered, labels)


def default_gateway() -> str | None:
    """IPv4 default gateway of this machine, if any."""
    if sys.platform == "win32":
        done = _run(
            [
                "powershell",
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |"
                " Sort-Object RouteMetric | Select-Object -First 1).NextHop",
            ],
            timeout=8,
        )
        if done is not None and done.returncode == 0:
            value = (done.stdout or b"").decode("utf-8", "replace").strip()
            if value:
                return value
        return None
    done = _run(["ip", "route", "show", "default"], timeout=5)
    if done is None:
        return None
    match = re.search(r"default via ([\d.]+)", (done.stdout or b"").decode("utf-8", "replace"))
    return match.group(1) if match else None


def internet_reachable(timeout: float = 2.5) -> bool:
    """Can we open a TCP session to a public anycast address?"""
    return tcp_open("1.1.1.1", 443, timeout) or tcp_open("8.8.8.8", 53, timeout)


def local_ipv4_addresses() -> list[str]:
    """Private IPv4 addresses of this machine (used for subnet discovery)."""
    addresses: set[str] = set()
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            addresses.add(info[4][0])
    except OSError:
        pass
    try:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.connect(("1.1.1.1", 53))
            addresses.add(sock.getsockname()[0])
        finally:
            sock.close()
    except OSError:
        pass
    return sorted(
        address
        for address in addresses
        if ipaddress.ip_address(address).is_private and not address.startswith("127.")
    )


def scan_network(
    ports: list[int] | tuple[int, ...] = (80, 443),
    timeout: float = 0.4,
    workers: int = 128,
    max_hosts: int = 1024,
) -> list[dict]:
    """Find devices with the plug's ports open on the local IPv4 subnets.

    Returns one entry per responsive host: {ip, ports, identity}. Intended as a
    discovery aid so you can read the plug's address out of the report.
    """
    hosts: list[str] = []
    for local in local_ipv4_addresses():
        network = ipaddress.ip_network(f"{local}/24", strict=False)
        hosts.extend(str(host) for host in network.hosts() if str(host) != local)
    hosts = hosts[:max_hosts]

    found: list[dict] = []

    def check(host: str) -> dict | None:
        open_ports = [p for p in ports if tcp_open(host, p, timeout)]
        if not open_ports:
            return None
        return {
            "ip": host,
            "ports": open_ports,
            "identity": http_identity(host, open_ports[0], timeout=1.5),
            "mac": arp_mac(host),
        }

    with ThreadPoolExecutor(max_workers=workers) as pool:
        futures = {pool.submit(check, host): host for host in hosts}
        for future in as_completed(futures):
            try:
                entry = future.result()
            except Exception:  # noqa: BLE001 - a scan must never abort the run
                continue
            if entry:
                found.append(entry)

    found.sort(key=lambda item: ipaddress.ip_address(item["ip"]))
    return found


def find_by_mac(
    macs: set[str] | list[str],
    ports: list[int] | tuple[int, ...] = (80, 443),
    timeout: float = 0.5,
) -> dict[str, dict]:
    """Map each known MAC to its current LAN entry, if it is still online.

    Used after a router reboot: the plugs keep their MAC but DHCP can hand them
    a new address. Finding the hardware lets UPSGuard follow the plug instead of
    mistaking the stale address for a power cut.
    """
    wanted = {mac for mac in (normalise_mac(item) for item in macs) if mac}
    if not wanted:
        return {}
    found: dict[str, dict] = {}
    for entry in scan_network(ports=ports, timeout=timeout):
        mac = normalise_mac(entry.get("mac"))
        if mac in wanted:
            found[mac] = entry
    return found
