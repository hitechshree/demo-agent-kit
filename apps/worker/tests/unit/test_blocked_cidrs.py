"""Private-address guard coverage and its parity with the Helm Squid `blockedCidrs` (ADR 0044)."""

from __future__ import annotations

import ipaddress
from pathlib import Path

import pytest
import yaml

from demo_agent.browser.egress import BLOCKED_CIDRS, PrivateAddressGuard, is_blocked_address

_CHART = Path(__file__).resolve().parents[4] / "infra" / "helm" / "demo-agent"
_DEV_ONLY_ALLOWED = {"10.0.0.0/8"}  # dev fixture app runs in-cluster (values-dev.yaml)


def _chart_blocked(name: str) -> list[str]:
    path = _CHART / name
    if not path.exists():
        pytest.skip(f"{path} not present (worker-only checkout)")
    values = yaml.safe_load(path.read_text(encoding="utf-8"))
    return [str(c) for c in values["egressProxy"]["blockedCidrs"]]


def _normalised(cidrs: list[str] | tuple[str, ...]) -> set[str]:
    return {str(ipaddress.ip_network(c)) for c in cidrs}


def test_helm_blocked_cidrs_match_worker_guard() -> None:
    assert _normalised(_chart_blocked("values.yaml")) == _normalised(BLOCKED_CIDRS)


def test_helm_dev_blocked_cidrs_only_drop_the_in_cluster_range() -> None:
    dev = _normalised(_chart_blocked("values-dev.yaml"))
    assert dev == _normalised(BLOCKED_CIDRS) - _DEV_ONLY_ALLOWED


def test_mapped_range_not_listed_because_it_is_decoded() -> None:
    assert "::ffff:0:0/96" not in _normalised(BLOCKED_CIDRS)


@pytest.mark.parametrize(
    "address",
    [
        "0.0.0.0",
        "0.1.2.3",
        "100.64.0.1",
        "192.0.0.8",
        "198.18.0.1",
        "198.19.255.254",
        "224.0.0.1",
        "239.255.255.250",
        "240.0.0.1",
        "255.255.255.255",
        "::",
        "64:ff9b::a9fe:a9fe",  # NAT64 of 169.254.169.254
        "64:ff9b:1::1",
        "2002:a00:1::1",  # 6to4 of 10.0.0.1
        "ff02::1",
        "fd00::1",
        "fe80::1",
        "fe80::1%eth0",
        "::ffff:127.0.0.1",
        "::ffff:10.1.2.3",
        "::ffff:169.254.169.254",
        "::ffff:224.0.0.1",
        "not-an-ip",
    ],
)
def test_blocked_addresses(address: str) -> None:
    assert is_blocked_address(address)


@pytest.mark.parametrize(
    "address",
    ["8.8.8.8", "1.1.1.1", "198.20.0.1", "223.255.255.255", "2606:4700::1111", "::ffff:8.8.8.8", "192.0.2.1"],
)
def test_public_addresses_allowed(address: str) -> None:
    assert not is_blocked_address(address)


@pytest.mark.parametrize(
    "url",
    [
        "http://[64:ff9b::7f00:1]/",
        "https://[2002:7f00:1::]/",
        "http://[ff02::1]/",
        "http://[::ffff:7f00:1]:8080/",
        "http://224.0.0.251/",
        "http://198.18.0.1/",
        "ws://0.0.0.0:9222/devtools",
    ],
)
async def test_guard_blocks_literal_hosts(url: str) -> None:
    assert await PrivateAddressGuard().blocks(url)


async def test_guard_blocks_name_resolving_to_new_ranges() -> None:
    async def resolver(host: str) -> list[str]:
        return ["93.184.215.14", "64:ff9b::a00:1"]

    assert await PrivateAddressGuard(resolver).blocks("https://rebind.example/")
