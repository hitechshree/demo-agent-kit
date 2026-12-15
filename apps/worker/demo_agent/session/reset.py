"""Sandbox reset before a session (04-worker.md section 1, `assigned`): `none`, `http_hook` or `playbook`.

The hook URL is tenant-supplied. Core.Api checks it when it is saved, but DNS can change afterwards, so
the worker checks again just before the call (ADR 0015): https only, the host must resolve to public
addresses only, and the connection goes to the address that was checked (the host name stays in the Host
header and TLS SNI, so the certificate is still verified against it). Local, dev and test allow http and
private addresses (the fixture app).
"""

from __future__ import annotations

import asyncio
import ipaddress
import socket
from urllib.parse import urlsplit, urlunsplit

import httpx
import structlog

log = structlog.get_logger(__name__)

RESET_TIMEOUT_S = 3.0
IpAddress = ipaddress.IPv4Address | ipaddress.IPv6Address


class ResetFailedError(RuntimeError):
    """The sandbox reset did not succeed; the session fails with `RESET_FAILED`."""


async def _resolve(host: str, port: int) -> list[IpAddress]:
    try:
        literal = ipaddress.ip_address(host)
    except ValueError:
        infos = await asyncio.get_running_loop().getaddrinfo(host, port, type=socket.SOCK_STREAM)
        return [ipaddress.ip_address(info[4][0]) for info in infos]
    return [literal]


def _pinned_url(parts: tuple[str, str, str, str, str], address: IpAddress, port: int | None) -> str:
    scheme, _, path, query, fragment = parts
    host = f"[{address}]" if address.version == 6 else str(address)
    netloc = f"{host}:{port}" if port else host
    return urlunsplit((scheme, netloc, path or "/", query, fragment))


async def check_hook_target(url: str, *, allow_private: bool) -> tuple[str, dict[str, str], dict[str, str]]:
    """The URL to call, the headers and the httpx extensions for a reset hook; ResetFailedError when the
    target is not allowed."""
    parts = urlsplit(url)
    host = parts.hostname
    if not host or parts.scheme not in ("https", "http") or parts.username or parts.password:
        raise ResetFailedError("reset hook URL is not valid")
    if parts.scheme != "https" and not allow_private:
        raise ResetFailedError("reset hook must use https")
    if allow_private:
        return url, {}, {}
    port = parts.port or 443
    try:
        addresses = await _resolve(host, port)
    except OSError:
        raise ResetFailedError("reset hook host does not resolve") from None
    if not addresses or any(not a.is_global for a in addresses):
        raise ResetFailedError("reset hook resolves to a non-public address")
    pinned = _pinned_url(
        (parts.scheme, parts.netloc, parts.path, parts.query, parts.fragment), addresses[0], parts.port
    )
    host_header = f"{host}:{parts.port}" if parts.port else host
    return pinned, {"Host": host_header}, {"sni_hostname": host}


async def reset_sandbox(
    method: str, hook_url: str | None, client: httpx.AsyncClient, *, allow_private: bool = False
) -> str:
    """Run the app's reset. Returns what was done: `none`, `http_hook` or `skipped`."""
    if method == "none":
        return "none"
    if method == "playbook":
        # Reset playbooks run through the playbook engine (task 1.9); until then the app is used as it is.
        log.warning("reset.playbook_not_available")
        return "skipped"
    if method != "http_hook" or not hook_url:
        raise ResetFailedError("reset hook not configured")
    target, headers, extensions = await check_hook_target(hook_url, allow_private=allow_private)
    try:
        response = await client.post(target, headers=headers, extensions=extensions, timeout=RESET_TIMEOUT_S)
    except httpx.HTTPError as exc:
        raise ResetFailedError(f"reset hook unreachable: {type(exc).__name__}") from None
    if response.status_code >= 300:
        raise ResetFailedError(f"reset hook answered {response.status_code}")
    return "http_hook"
