"""Tiny webhook receiver used to test the notification pipeline locally.

    python tools/test_webhook.py 8765 runtime/webhook-test.jsonl
"""

from __future__ import annotations

import json
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


class Handler(BaseHTTPRequestHandler):
    outbox = Path(sys.argv[2] if len(sys.argv) > 2 else "runtime/webhook-test.jsonl")

    def do_POST(self) -> None:  # noqa: N802 - http.server API
        length = int(self.headers.get("Content-Length", 0))
        raw = self.rfile.read(length)
        try:
            payload = json.loads(raw.decode("utf-8"))
        except json.JSONDecodeError:
            payload = {"raw": raw.decode("utf-8", "replace")}
        self.outbox.parent.mkdir(parents=True, exist_ok=True)
        with self.outbox.open("a", encoding="utf-8") as handle:
            handle.write(json.dumps({"path": self.path, "payload": payload}) + "\n")
        print(f"POST {self.path}: {json.dumps(payload)[:200]}", flush=True)
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b'{"ok":true}')

    def log_message(self, *args) -> None:  # keep the console readable
        pass


def main() -> None:
    port = int(sys.argv[1] if len(sys.argv) > 1 else 8765)
    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    print(f"listening on http://127.0.0.1:{port}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
