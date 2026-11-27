"""Tests for the Telegram-specific HTTPS helper.

    python tools/test_http_client.py

No real network is used: sockets, DNS and the send function are stubbed.
"""

from __future__ import annotations

import socket
import ssl
import sys
import urllib.error
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import http_client  # noqa: E402
import notify_channels  # noqa: E402

failures: list[str] = []


def check(label: str, actual, expected) -> None:
    if actual == expected:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}: expected {expected!r}, got {actual!r}")
        failures.append(label)


def main() -> int:
    print("IPv4 pinning")
    calls: dict = {}
    real_getaddrinfo = socket.getaddrinfo
    real_socket = socket.socket

    class FakeSocket:
        def __init__(self, family, socktype, proto) -> None:
            calls["family"] = family

        def settimeout(self, _timeout) -> None:
            pass

        def bind(self, _address) -> None:
            pass

        def connect(self, address) -> None:
            calls["address"] = address

        def close(self) -> None:
            pass

    def fake_getaddrinfo(host, port, family=0, type=0, proto=0, flags=0):
        calls["requested_family"] = family
        return [
            (
                socket.AF_INET,
                socket.SOCK_STREAM,
                6,
                "",
                ("149.154.166.110", int(port)),
            )
        ]

    socket.getaddrinfo = fake_getaddrinfo
    socket.socket = lambda family, socktype, proto: FakeSocket(family, socktype, proto)
    try:
        http_client._create_connection_ipv4(("api.telegram.org", 443), timeout=5)
    finally:
        socket.getaddrinfo = real_getaddrinfo
        socket.socket = real_socket
    check("resolver asked for A records only", calls["requested_family"], socket.AF_INET)
    check("uses the IPv4 address", calls["address"][0], "149.154.166.110")
    check("socket is IPv4", calls["family"], socket.AF_INET)

    print("\nhandler wiring")
    handler = http_client._IPv4HTTPSHandler()
    captured: dict = {}

    def fake_do_open(http_class, request, **kwargs):
        captured["class"] = http_class
        captured["kwargs"] = kwargs
        return "opened"

    handler.do_open = fake_do_open
    request = urllib.request.Request("https://api.telegram.org/bot1:x/getMe")
    check("https_open returns do_open result", handler.https_open(request), "opened")
    check(
        "https_open uses the IPv4 connection class",
        captured["class"] is http_client._IPv4HTTPSConnection,
        True,
    )
    check(
        "https_open forwards the SSL context",
        isinstance(captured["kwargs"].get("context"), ssl.SSLContext),
        True,
    )

    print("\nretries")
    attempts = {"n": 0}

    def flaky():
        attempts["n"] += 1
        if attempts["n"] < 3:
            raise ConnectionResetError(10054, "reset")
        return "sent"

    check("a transient reset is retried", http_client.with_retries(flaky, attempts=3, delay=0), "sent")
    check("three attempts were made", attempts["n"], 3)

    def bad_token():
        raise urllib.error.HTTPError("https://api.telegram.org", 401, "Unauthorized", {}, None)

    attempts["n"] = 0
    try:
        http_client.with_retries(bad_token, attempts=3, delay=0)
        raised = False
    except urllib.error.HTTPError:
        raised = True
    check("an HTTP error is not retried", raised, True)

    print("\nhost routing")
    saved_ipv4, saved_default = http_client._IPV4_OPENER, http_client._DEFAULT_OPENER

    class FakeOpener:
        def __init__(self, name: str) -> None:
            self.name = name

        def open(self, _request, timeout=None):
            return self.name

    http_client._IPV4_OPENER = FakeOpener("ipv4")
    http_client._DEFAULT_OPENER = FakeOpener("default")
    try:
        telegram = urllib.request.Request("https://api.telegram.org/bot1:x/getMe")
        other = urllib.request.Request("https://example.com/hook")
        check("Telegram goes through IPv4", http_client.open_request(telegram, 5), "ipv4")
        check("other hosts keep the default route", http_client.open_request(other, 5), "default")
    finally:
        http_client._IPV4_OPENER, http_client._DEFAULT_OPENER = saved_ipv4, saved_default

    print("\ncommand replies")
    channel = notify_channels.TelegramChannel(
        {"bot_token": "1:x", "chat_id": "864105847"}, timeout=3
    )
    sent = {"n": 0}
    real_post = notify_channels._post_json

    def fake_post(_url, _payload, _timeout):
        sent["n"] += 1
        if sent["n"] < 3:
            raise ConnectionResetError(10054, "reset")
        return 200, b'{"ok": true}'

    notify_channels._post_json = fake_post
    try:
        delivered = channel.send_text("hello")
    finally:
        notify_channels._post_json = real_post
    check("a reply survives two resets", delivered, True)
    check("the reply was attempted three times", sent["n"], 3)

    print()
    if failures:
        print(f"{len(failures)} test(s) failed")
        return 1
    print("all HTTP client tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
