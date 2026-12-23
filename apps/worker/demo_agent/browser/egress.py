"""Browser egress hardening (ADR 0044): proxy credentials, minimal browser environment, private-address guard.

- `session_proxy`: the browser reaches the internet only through the egress proxy (EGRESS_PROXY_URL),
  as user `<session_id>` with the per-session token from `AssignSession`, so the proxy applies that
  session's allowlist.
- `browser_env`: Chromium is started with an allowlisted environment, never the worker's own (which holds
  LLM/STT/TTS, Redis, RabbitMQ and LiveKit secrets).
- `PrivateAddressGuard`: second layer behind the proxy; requests to hosts resolving to private, loopback,
  link-local, ULA, multicast, reserved or IPv4-embedding (NAT64, 6to4)
  addresses (BLOCKED_CIDRS) are refused in the request route.
"""

from __future__ import annotations

import asyncio
import ipaddress
import os
import time
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass
from urllib.parse import urlsplit

from playwright.async_api import ProxySettings

DEV_ENVIRONMENTS = frozenset({"local", "dev", "test"})

# Variables Chromium (and the X/fontconfig stack under it) needs; everything else stays in the worker process.
BROWSER_ENV_ALLOWLIST = frozenset(
    {
        "PATH",
        "HOME",
        "TMPDIR",
        "TMP",
        "TEMP",
        "LANG",
        "LANGUAGE",
        "LC_ALL",
        "LC_CTYPE",
        "TZ",
        "XDG_RUNTIME_DIR",
        "XDG_CONFIG_HOME",
        "XDG_CACHE_HOME",
        "FONTCONFIG_PATH",
        "FONTCONFIG_FILE",
        # Windows (local development only)
        "SYSTEMROOT",
        "WINDIR",
        "COMSPEC",
        "PATHEXT",
        "LOCALAPPDATA",
        "APPDATA",
        "USERPROFILE",
        "PROGRAMFILES",
        "PROGRAMFILES(X86)",
        "PROGRAMDATA",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
    }
)

# Keep in step with `egressProxy.blockedCidrs` in infra/helm/demo-agent/values.yaml (Squid `blocked_dst`);
# tests/unit/test_blocked_cidrs.py fails when they drift. IPv4-mapped IPv6 (::ffff:0:0/96) is not listed: the
# embedded IPv4 address is decoded and checked against the IPv4 ranges instead (listing it in Squid would risk
# matching every IPv4 destination, which Squid may hold internally in mapped form).
BLOCKED_CIDRS = (
    "0.0.0.0/8",  # "this network"
    "10.0.0.0/8",
    "100.64.0.0/10",  # carrier-grade NAT
    "127.0.0.0/8",
    "169.254.0.0/16",  # link-local, cloud metadata
    "172.16.0.0/12",
    "192.0.0.0/24",  # IETF protocol assignments
    "192.168.0.0/16",
    "198.18.0.0/15",  # benchmarking
    "224.0.0.0/4",  # multicast
    "240.0.0.0/4",  # reserved, broadcast
    "::/128",
    "::1/128",
    "64:ff9b::/96",  # NAT64 (embeds IPv4)
    "64:ff9b:1::/48",  # local-use NAT64
    "2002::/16",  # 6to4 (embeds IPv4)
    "fc00::/7",
    "fe80::/10",
    "ff00::/8",  # multicast
)
BLOCKED_NETWORKS = tuple(ipaddress.ip_network(cidr) for cidr in BLOCKED_CIDRS)
_GUARDED_SCHEMES = frozenset({"http", "https", "ws", "wss"})
RESOLVE_CACHE_S = 60.0

Resolver = Callable[[str], Awaitable[list[str]]]


class EgressProxyError(RuntimeError):
    """The session cannot get a proxied browser; `code` is the session error code."""

    def __init__(self, code: str, detail: str) -> None:
        super().__init__(detail)
        self.code = code


@dataclass(frozen=True)
class ProxyCredentials:
    server: str
    username: str
    password: str

    def __repr__(self) -> str:  # never print the token (hard rule 12)
        return f"ProxyCredentials(server={self.server!r}, username={self.username!r}, password='***')"

    def playwright(self) -> ProxySettings:
        return {"server": self.server, "username": self.username, "password": self.password}


def proxy_required(environment: str) -> bool:
    return environment not in DEV_ENVIRONMENTS


def session_proxy(
    proxy_url: str, *, required: bool, session_id: str, token: str | None
) -> ProxyCredentials | None:
    """The browser's proxy for this session, None when no proxy is configured (local development)."""
    if not proxy_url:
        if required:
            raise EgressProxyError(
                "EGRESS_PROXY_REQUIRED", "EGRESS_PROXY_URL is required outside local, dev and test"
            )
        return None
    if not token:
        raise EgressProxyError("EGRESS_PROXY_TOKEN_MISSING", "the assignment carries no egress proxy token")
    return ProxyCredentials(proxy_url, session_id, token)


BrowserEnv = dict[str, str | float | bool]  # Playwright's `env` type


def browser_env(
    extra: Mapping[str, str] | None = None, source: Mapping[str, str] | None = None
) -> BrowserEnv:
    """Chromium's environment: allowlisted names from `source` (default os.environ) plus `extra`."""
    env = os.environ if source is None else source
    out: BrowserEnv = {name: value for name, value in env.items() if name.upper() in BROWSER_ENV_ALLOWLIST}
    out.update(extra or {})
    return out


def is_blocked_address(address: str) -> bool:
    try:
        ip = ipaddress.ip_address(address.split("%", 1)[0])
    except ValueError:
        return True  # not an address at all: refuse
    if isinstance(ip, ipaddress.IPv6Address) and ip.ipv4_mapped is not None:
        ip = ip.ipv4_mapped
    return any(ip in net for net in BLOCKED_NETWORKS)


async def _system_resolver(host: str) -> list[str]:
    infos = await asyncio.get_running_loop().getaddrinfo(host, None)
    return [str(info[4][0]) for info in infos]


class PrivateAddressGuard:
    """Refuses URLs whose host is, or resolves to, a private/loopback/link-local/ULA address (fail closed)."""

    def __init__(
        self,
        resolver: Resolver | None = None,
        *,
        cache_s: float = RESOLVE_CACHE_S,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._resolve = resolver or _system_resolver
        self._cache_s = cache_s
        self._clock = clock
        self._cache: dict[str, tuple[float, bool]] = {}

    async def blocks(self, url: str) -> bool:
        parts = urlsplit(url)
        if parts.scheme not in _GUARDED_SCHEMES:
            return False  # data:, blob:, about: never leave the browser
        host = (parts.hostname or "").rstrip(".")
        if not host:
            return True
        try:
            ipaddress.ip_address(host.split("%", 1)[0])
        except ValueError:
            return await self._resolved_blocked(host)
        return is_blocked_address(host)

    async def _resolved_blocked(self, host: str) -> bool:
        now = self._clock()
        cached = self._cache.get(host)
        if cached is not None and cached[0] > now:
            return cached[1]
        try:
            addresses = await self._resolve(host)
        except (OSError, UnicodeError):
            addresses = []
        blocked = not addresses or any(is_blocked_address(a) for a in addresses)
        self._cache[host] = (now + self._cache_s, blocked)
        return blocked
