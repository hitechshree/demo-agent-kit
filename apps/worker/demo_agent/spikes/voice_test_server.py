"""Local page + token server for apps/widget/dev/voice-test.html (task 0.6). Binds 127.0.0.1 only.

`python -m demo_agent.spikes.voice_test_server` then open http://127.0.0.1:8090/. Needs LIVEKIT_URL (browser-
reachable, e.g. ws://127.0.0.1:7880), LIVEKIT_API_KEY and LIVEKIT_API_SECRET in the environment.
"""

from __future__ import annotations

import json
import os
import secrets
from datetime import timedelta
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

import structlog
from livekit import api

from demo_agent.spikes.voice_agent import ROOM_PATTERN

log = structlog.get_logger(__name__)
PAGE = Path(__file__).resolve().parents[4] / "apps" / "widget" / "dev" / "voice-test.html"
HOST, PORT = "127.0.0.1", 8090
TOKEN_TTL = timedelta(minutes=15)
CSP = (
    "default-src 'self'; script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; "
    "connect-src 'self' ws: wss: http: https:; media-src 'self' blob:; style-src 'self' 'unsafe-inline'"
)


def issue_token(room: str, key: str, secret: str) -> str:
    """A join-only token for one spike room; the room name must match the bench pattern."""
    if not ROOM_PATTERN.fullmatch(room):
        raise ValueError("room name not allowed")
    grants = api.VideoGrants(room_join=True, room=room, can_publish=True, can_subscribe=True)
    return (
        api.AccessToken(key, secret)
        .with_identity(f"buyer-{secrets.token_hex(4)}")
        .with_name("Buyer")
        .with_grants(grants)
        .with_ttl(TOKEN_TTL)
        .to_jwt()
    )


class Handler(BaseHTTPRequestHandler):
    server_version = "voice-test"

    def do_GET(self) -> None:
        parts = urlsplit(self.path)
        if parts.path in ("/", "/voice-test.html"):
            self._send(HTTPStatus.OK, PAGE.read_bytes(), "text/html; charset=utf-8")
        elif parts.path == "/token":
            self._token(parse_qs(parts.query).get("room", [""])[0])
        else:
            self._send(HTTPStatus.NOT_FOUND, b"not found", "text/plain")

    def _token(self, room: str) -> None:
        try:
            token = issue_token(room, os.environ["LIVEKIT_API_KEY"], os.environ["LIVEKIT_API_SECRET"])
        except (ValueError, KeyError):
            self._send(
                HTTPStatus.BAD_REQUEST, b'{"error":"bad room or server not configured"}', "application/json"
            )
            return
        body = json.dumps({"url": os.environ.get("LIVEKIT_URL", "ws://127.0.0.1:7880"), "token": token})
        self._send(HTTPStatus.OK, body.encode(), "application/json")

    def _send(self, status: HTTPStatus, body: bytes, content_type: str) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Security-Policy", CSP)
        self.send_header("X-Content-Type-Options", "nosniff")
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, format: str, *args: object) -> None:
        log.info("voice_test.request", path=urlsplit(self.path).path)  # never the query (room) or token


def main() -> None:
    with ThreadingHTTPServer((HOST, PORT), Handler) as httpd:
        log.info("voice_test.listening", url=f"http://{HOST}:{PORT}/")
        httpd.serve_forever()


if __name__ == "__main__":
    main()
