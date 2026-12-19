#!/usr/bin/env python3
"""Squid helper enforcing the per-session egress allowlist (ADR 0028). Standard library only.

Two modes, one per Squid helper line protocol:

  auth  basic auth helper.   stdin "<session_id> <token>"  -> "OK" / "ERR"
  acl   external ACL helper. stdin "<session_id> <host> <port>" -> "OK" / "ERR"

State lives in Redis, written when a session is assigned (writer side NOT built yet, see ADR 0028):

  HSET egress:session:<session_id> token_sha256 <hex sha256 of the proxy token>
       url_allowlist '<JSON list of globs>'
  EXPIRE egress:session:<session_id> <session max seconds + margin>

The url_allowlist globs are the target app's `url_allowlist` (hard rule 3), e.g. "https://*.acme.com/**".
Only the host[:port] part is used here; path rules stay with the worker's guardrails. Globs whose host is a
bare wildcard are ignored (fail closed). Any error answers ERR.
"""

from __future__ import annotations

import fnmatch
import hashlib
import hmac
import json
import os
import re
import socket
import ssl
import sys
import urllib.parse

KEY_PREFIX = "egress:session:"
SESSION_ID = re.compile(r"^[0-9a-fA-F-]{36}$")
HOST_PART = re.compile(r"^(?:(?P<scheme>\*|https?)://)?(?P<host>[^/?#]+)")
DEFAULT_PORTS = {"http": 80, "https": 443}
TIMEOUT_S = 2.0


def allowed_hosts(globs: list[str]) -> list[tuple[str, int | None]]:
    """(host glob, port or None for the scheme's default ports) for every usable allowlist entry."""
    out: list[tuple[str, int | None]] = []
    for g in globs:
        m = HOST_PART.match(g.strip())
        if not m:
            continue
        host, _, port = m.group("host").lower().partition(":")
        if not host or set(host) <= {"*", "."}:
            continue  # "**", "*", "*.*": far too broad, refuse
        scheme = m.group("scheme")
        if port.isdigit():
            out.append((host, int(port)))
        elif scheme in DEFAULT_PORTS:
            out.append((host, DEFAULT_PORTS[scheme]))
        else:
            out.append((host, None))
    return out


def host_allowed(globs: list[str], host: str, port: int) -> bool:
    host = host.lower().rstrip(".")
    for pattern, allowed_port in allowed_hosts(globs):
        port_ok = port in (80, 443) if allowed_port is None else port == allowed_port
        if port_ok and fnmatch.fnmatchcase(host, pattern):
            return True
    return False


def token_matches(expected_sha256: str | None, token: str) -> bool:
    if not expected_sha256:
        return False
    actual = hashlib.sha256(token.encode("utf-8")).hexdigest()
    return hmac.compare_digest(actual, expected_sha256.lower())


class Redis:
    """Minimal RESP client: AUTH, SELECT and HMGET are all the helper needs."""

    def __init__(self, url: str) -> None:
        parts = urllib.parse.urlsplit(url)
        raw = socket.create_connection((parts.hostname or "localhost", parts.port or 6379), timeout=TIMEOUT_S)
        if parts.scheme == "rediss":
            raw = ssl.create_default_context().wrap_socket(raw, server_hostname=parts.hostname)
        self._file = raw.makefile("rwb")
        if parts.password:
            user = urllib.parse.unquote(parts.username) if parts.username else None
            pwd = urllib.parse.unquote(parts.password)
            if user:
                self.call("AUTH", user, pwd)
            else:
                self.call("AUTH", pwd)
        db = parts.path.lstrip("/")
        if db.isdigit() and db != "0":
            self.call("SELECT", db)

    def call(self, *args: str) -> object:
        payload = [f"*{len(args)}\r\n".encode()]
        for a in args:
            b = a.encode("utf-8")
            payload.append(b"$%d\r\n%s\r\n" % (len(b), b))
        self._file.write(b"".join(payload))
        self._file.flush()
        return self._read()

    def _read(self) -> object:
        line = self._file.readline().rstrip(b"\r\n")
        kind, rest = line[:1], line[1:]
        if kind == b"+":
            return rest.decode()
        if kind == b"-":
            raise RuntimeError("redis error")
        if kind == b":":
            return int(rest)
        if kind == b"$":
            n = int(rest)
            if n < 0:
                return None
            data = self._file.read(n + 2)[:-2]
            return data.decode("utf-8")
        if kind == b"*":
            return [self._read() for _ in range(int(rest))]
        raise RuntimeError("bad redis reply")


def session_state(redis: Redis, session_id: str) -> tuple[str | None, list[str]]:
    reply = redis.call("HMGET", KEY_PREFIX + session_id, "token_sha256", "url_allowlist")
    if not isinstance(reply, list) or len(reply) != 2:
        return None, []
    token, allow = reply
    globs = json.loads(allow) if isinstance(allow, str) else []
    return (token if isinstance(token, str) else None), [g for g in globs if isinstance(g, str)]


def answer(mode: str, line: str, redis: Redis) -> str:
    fields = [urllib.parse.unquote(f) for f in line.split()]
    if not fields or not SESSION_ID.match(fields[0]):
        return "ERR"
    token_hash, globs = session_state(redis, fields[0])
    if mode == "auth" and len(fields) == 2:
        return "OK" if token_matches(token_hash, fields[1]) else "ERR"
    if mode == "acl" and len(fields) == 3 and fields[2].isdigit():
        return "OK" if host_allowed(globs, fields[1], int(fields[2])) else "ERR"
    return "ERR"


def main() -> None:
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    url = os.environ.get("REDIS_URL", "")
    redis: Redis | None = None
    for line in sys.stdin:
        try:
            redis = redis or Redis(url)
            result = answer(mode, line, redis)
        except Exception:  # noqa: BLE001 - fail closed, reconnect on the next line
            redis, result = None, "ERR"
        sys.stdout.write(result + "\n")
        sys.stdout.flush()


if __name__ == "__main__":
    main()
