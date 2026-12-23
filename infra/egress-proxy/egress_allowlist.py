#!/usr/bin/env python3
"""Squid helper enforcing the per-session egress allowlist (ADR 0028). Standard library only.

Two modes, one per Squid helper line protocol:

  auth  basic auth helper.   stdin "<session_id> <token>"  -> "OK" / "ERR"
  acl   external ACL helper. stdin "<session_id> <host> <port>" -> "OK" / "ERR"

State lives in Redis (format and writers: ADR 0044). Only the control plane writes these keys; workers have no
access to the `egress:` prefix (Redis ACL in the Helm values, `redisAcl`).

  egress:session:<session_id>  HASH, written by the Orchestrator at assignment, deleted when the session ends;
                                TTL = the session's max minutes + 10 minutes
      token_sha256   hex SHA-256 of the per-session proxy token (the token itself travels only in AssignSession)
      app_id         the session's target app
      url_allowlist  JSON list of globs: the app's `url_allowlist` when the session was assigned
  egress:app:<app_id>          HASH, written by Core.Api whenever a target app is created or its allowlist changes;
                                TTL 24 hours
      url_allowlist  JSON list of globs (current value)

The app's current list wins over the session's snapshot, so an allowlist edit reaches live sessions at once.
The url_allowlist globs are the target app's `url_allowlist` (hard rule 3), e.g. "https://*.acme.com/**".
Only the host[:port] part is used here; path rules stay with the worker's guardrails. Globs whose host is a
bare wildcard are ignored (fail closed); IP literals and IDN hosts (compared in punycode) must match exactly or
by their non-wildcard labels. Any error answers ERR.
"""

from __future__ import annotations

import fnmatch
import hashlib
import hmac
import ipaddress
import json
import os
import re
import socket
import ssl
import sys
import urllib.parse

KEY_PREFIX = "egress:session:"
APP_KEY_PREFIX = "egress:app:"
SESSION_ID = re.compile(r"^[0-9a-fA-F-]{36}$")
HOST_PART = re.compile(r"^(?:(?P<scheme>\*|https?)://)?(?P<host>\[[0-9a-fA-F:.]+\]|[^/?#:]+)(?::(?P<port>[^/?#]*))?")
HOST_CHARS = re.compile(r"^[a-z0-9*.\-_:]+$")
DEFAULT_PORTS = {"http": 80, "https": 443}
TIMEOUT_S = 2.0


def ip_literal(host: str) -> str | None:
    """The canonical text of an IPv4/IPv6 literal (brackets optional), else None."""
    try:
        return str(ipaddress.ip_address(host.strip("[]")))
    except ValueError:
        return None


def ascii_host(host: str) -> str | None:
    """Lower-case punycode form of a host glob or a destination host; None when it cannot be encoded."""
    host = host.strip().lower().rstrip(".")
    literal = ip_literal(host)
    if literal is not None:
        return literal
    labels = []
    for label in host.split("."):
        if label.isascii():
            labels.append(label)
            continue
        if "*" in label:
            return None  # a wildcard inside an IDN label cannot be compared in punycode
        try:
            labels.append(label.encode("idna").decode("ascii"))
        except UnicodeError:
            return None
    out = ".".join(labels)
    return out if out and HOST_CHARS.match(out) else None


def allowed_hosts(globs: list[str]) -> list[tuple[str, int | None]]:
    """(host glob, port or None for the scheme's default ports) for every usable allowlist entry."""
    out: list[tuple[str, int | None]] = []
    for g in globs:
        m = HOST_PART.match(g.strip())
        if not m:
            continue
        host = ascii_host(m.group("host"))
        if not host or set(host) <= {"*", "."}:
            continue  # "**", "*", "*.*": far too broad, refuse
        port = m.group("port") or ""
        scheme = m.group("scheme")
        if port.isdigit():
            out.append((host, int(port)))
        elif port:
            continue  # "host:*" or garbage: refuse
        elif scheme in DEFAULT_PORTS:
            out.append((host, DEFAULT_PORTS[scheme]))
        else:
            out.append((host, None))
    return out


def host_matches(pattern: str, host: str) -> bool:
    if ip_literal(host) is not None or ip_literal(pattern) is not None:
        return pattern == host  # never a wildcard match against an address
    return fnmatch.fnmatchcase(host, pattern)


def host_allowed(globs: list[str], host: str, port: int) -> bool:
    target = ascii_host(host)
    if target is None:
        return False
    for pattern, allowed_port in allowed_hosts(globs):
        port_ok = port in (80, 443) if allowed_port is None else port == allowed_port
        if port_ok and host_matches(pattern, target):
            return True
    return False


def token_matches(expected_sha256: str | None, token: str) -> bool:
    if not expected_sha256:
        return False
    actual = hashlib.sha256(token.encode("utf-8")).hexdigest()
    return hmac.compare_digest(actual, expected_sha256.lower())


class Redis:
    """Minimal RESP client: AUTH, SELECT, HMGET and HGET are all the helper needs."""

    def __init__(self, url: str) -> None:
        parts = urllib.parse.urlsplit(url)
        raw = socket.create_connection((parts.hostname or "localhost", parts.port or 6379), timeout=TIMEOUT_S)
        if parts.scheme == "rediss":
            raw = ssl.create_default_context().wrap_socket(raw, server_hostname=parts.hostname)
        self._sock = raw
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

    def close(self) -> None:
        self._file.close()
        self._sock.close()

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


def parse_globs(raw: object) -> list[str] | None:
    if not isinstance(raw, str):
        return None
    value = json.loads(raw)
    return [g for g in value if isinstance(g, str)] if isinstance(value, list) else []


def session_state(redis: Redis, session_id: str) -> tuple[str | None, list[str]]:
    """(token hash, effective globs): the app's current allowlist when present, else the session's snapshot."""
    reply = redis.call("HMGET", KEY_PREFIX + session_id, "token_sha256", "url_allowlist", "app_id")
    if not isinstance(reply, list) or len(reply) != 3:
        return None, []
    token, allow, app_id = reply
    if not isinstance(token, str):
        return None, []
    globs = parse_globs(allow) or []
    if isinstance(app_id, str) and SESSION_ID.match(app_id):
        current = parse_globs(redis.call("HGET", APP_KEY_PREFIX + app_id, "url_allowlist"))
        if current is not None:
            globs = current
    return token, globs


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
