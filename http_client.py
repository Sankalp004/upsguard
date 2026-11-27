"""HTTPS helper tuned for the Telegram Bot API.

Telegram publishes both A and AAAA records. On some networks the IPv6 path is
broken while IPv4 is fine, and ``urllib`` tries the AAAA address first. The
symptom is an intermittent

    ConnectionResetError: [WinError 10054] An existing connection was forcibly
    closed by the remote host

during the TLS handshake, so a command executes but its reply is lost.

Two protections live here:

* Telegram requests are pinned to IPv4 (the hostname is still used for SNI and
  certificate verification).
* A small retry helper for writes that must not disappear - a command reply is
  useless if it is silently dropped once.
"""

from __future__ import annotations

import http.client
import logging
import socket
import ssl
import time
import urllib.error
import urllib.parse
import urllib.request

log = logging.getLogger("upsguard")

USER_AGENT = "UPSGuard/1.0"

# Hosts where the IPv6 route has proven unreliable. Keep this narrow: other
# endpoints (self-hosted ntfy, webhooks) may legitimately be IPv6-only.
_IPV4_HOSTS = {"api.telegram.org"}

_TRANSIENT = (urllib.error.URLError, TimeoutError, ConnectionError, ssl.SSLError)


def _create_connection_ipv4(
    address,
    timeout=socket._GLOBAL_DEFAULT_TIMEOUT,
    source_address=None,
):
    """``socket.create_connection`` restricted to A records."""
    host, port = address
    infos = socket.getaddrinfo(host, port, socket.AF_INET, socket.SOCK_STREAM)
    error: OSError | None = None
    for family, socktype, proto, _canonname, sockaddr in infos:
        sock = None
        try:
            sock = socket.socket(family, socktype, proto)
            if timeout is not socket._GLOBAL_DEFAULT_TIMEOUT:
                sock.settimeout(timeout)
            if source_address:
                sock.bind(source_address)
            sock.connect(sockaddr)
            return sock
        except OSError as exc:
            error = exc
            if sock is not None:
                try:
                    sock.close()
                except OSError:
                    pass
    if error is not None:
        raise error
    raise OSError(f"no IPv4 address for {host}")


class _IPv4HTTPSConnection(http.client.HTTPSConnection):
    """HTTPSConnection that resolves the hostname to IPv4 only."""

    def connect(self) -> None:
        original = self._create_connection
        self._create_connection = _create_connection_ipv4
        try:
            super().connect()
        finally:
            self._create_connection = original


class _IPv4HTTPSHandler(urllib.request.HTTPSHandler):
    def https_open(self, req):
        # Python 3.14 dropped HTTPSHandler._check_hostname: the handler now
        # always owns a ready-made SSLContext in self._context.
        return self.do_open(_IPv4HTTPSConnection, req, context=self._context)


_IPV4_OPENER = urllib.request.build_opener(_IPv4HTTPSHandler())
_DEFAULT_OPENER = urllib.request.build_opener()


def open_request(request: urllib.request.Request, timeout: float):
    """Open a request, pinning Telegram to IPv4 so a broken AAAA route cannot
    turn a successful reply into a handshake reset."""
    host = (urllib.parse.urlsplit(request.full_url).hostname or "").lower()
    opened = _IPV4_OPENER if host in _IPV4_HOSTS else _DEFAULT_OPENER
    return opened.open(request, timeout=timeout)


def with_retries(operation, attempts: int = 3, delay: float = 0.7, label: str = "request"):
    """Run a network write again after a transient connection failure.

    HTTP errors are permanent (bad token, blocked chat, ...) and are re-raised
    immediately. Connection resets, TLS errors and timeouts are retried with a
    short, increasing pause.
    """
    attempts = max(1, int(attempts))
    for attempt in range(1, attempts + 1):
        try:
            return operation()
        except urllib.error.HTTPError:
            raise
        except _TRANSIENT as exc:
            if attempt >= attempts:
                raise
            wait = max(0.0, delay * attempt)
            log.warning(
                "%s failed (attempt %s/%s): %s - retrying in %.1fs",
                label,
                attempt,
                attempts,
                exc,
                wait,
            )
            time.sleep(wait)
