"""Browser egress hardening (ADR 0044): proxy credentials, minimal browser env, private-address guard."""

from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import pytest
import respx

from demo_agent.browser import runtime as runtime_module
from demo_agent.browser.egress import (
    EgressProxyError,
    PrivateAddressGuard,
    ProxyCredentials,
    browser_env,
    is_blocked_address,
    proxy_required,
    session_proxy,
)
from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.runtime import BrowserRuntime, ChromiumHost
from demo_agent.config import WorkerSettings
from demo_agent.contracts.models import AssignSession
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.session.context import SessionContext
from tests.unit.conftest import SESSION_ID, assignment_dict, context_dict
from tests.unit.test_lifecycle import _expect_failed_session, make, mock_context, run_with

PROXY = "http://egress-proxy:3128"
TOKEN = "t" * 43
SECRET_VARS = {
    "OPENAI_API_KEY": "sk-live",
    "ANTHROPIC_API_KEY": "a",
    "STT_API_KEY": "s",
    "TTS_API_KEY": "t",
    "REDIS_URL": "redis://:pw@redis:6379/0",
    "RABBITMQ_URL": "amqp://u:pw@rabbitmq/",
    "LIVEKIT_API_SECRET": "lk",
    "WORKER_STATE_KEY": "k",
}

# ----- proxy credentials -----


def test_no_proxy_in_local_development() -> None:
    assert session_proxy("", required=False, session_id="s", token=None) is None


def test_proxy_is_required_outside_dev() -> None:
    assert proxy_required("prod") and proxy_required("staging")
    assert not proxy_required("local") and not proxy_required("test")
    with pytest.raises(EgressProxyError) as err:
        session_proxy("", required=True, session_id="s", token=TOKEN)
    assert err.value.code == "EGRESS_PROXY_REQUIRED"


def test_proxy_needs_the_assignment_token() -> None:
    with pytest.raises(EgressProxyError) as err:
        session_proxy(PROXY, required=True, session_id="s", token=None)
    assert err.value.code == "EGRESS_PROXY_TOKEN_MISSING"


def test_proxy_credentials_are_the_session_and_token_and_never_print() -> None:
    creds = session_proxy(PROXY, required=True, session_id=str(SESSION_ID), token=TOKEN)
    assert creds is not None
    assert creds.playwright() == {
        "server": PROXY,
        "username": str(SESSION_ID),
        "password": TOKEN,
        "bypass": "<-loopback>",
    }
    assert TOKEN not in repr(creds)


def test_settings_default_private_guard_by_environment() -> None:
    assert not WorkerSettings(environment="local").block_private_networks
    assert WorkerSettings(environment="prod").block_private_networks
    assert not WorkerSettings(environment="prod", browser_block_private_networks=False).block_private_networks
    assert WorkerSettings(environment="dev", browser_block_private_networks=True).block_private_networks


# ----- minimal browser environment -----


def test_browser_env_drops_secrets_and_keeps_basics() -> None:
    source = {**SECRET_VARS, "PATH": "/usr/bin", "HOME": "/tmp", "Lang": "C.UTF-8", "TZ": "UTC"}
    env = browser_env({"DISPLAY": ":99"}, source=source)
    assert env == {"PATH": "/usr/bin", "HOME": "/tmp", "Lang": "C.UTF-8", "TZ": "UTC", "DISPLAY": ":99"}


def test_browser_env_defaults_to_the_process_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    for name, value in SECRET_VARS.items():
        monkeypatch.setenv(name, value)
    env = browser_env()
    assert not set(SECRET_VARS) & {k.upper() for k in env}
    assert "PATH" in {k.upper() for k in env}


# ----- private-address guard -----


@pytest.mark.parametrize(
    ("address", "blocked"),
    [
        ("10.1.2.3", True),
        ("172.20.0.1", True),
        ("192.168.1.1", True),
        ("169.254.169.254", True),
        ("127.0.0.1", True),
        ("100.64.0.1", True),
        ("::1", True),
        ("fd00::1", True),
        ("fe80::1%eth0", True),
        ("::ffff:10.0.0.1", True),
        ("not-an-ip", True),
        ("93.184.216.34", False),
        ("2606:2800:220:1::1", False),
    ],
)
def test_blocked_addresses(address: str, blocked: bool) -> None:
    assert is_blocked_address(address) is blocked


class FakeResolver:
    def __init__(self, answers: dict[str, list[str]]) -> None:
        self.answers = answers
        self.calls: list[str] = []

    async def __call__(self, host: str) -> list[str]:
        self.calls.append(host)
        if host not in self.answers:
            raise OSError("NXDOMAIN")
        return self.answers[host]


async def test_guard_checks_literals_and_resolved_hosts() -> None:
    resolver = FakeResolver(
        {"app.acme.com": ["93.184.216.34"], "rebind.acme.com": ["93.184.216.34", "10.0.0.7"], "empty": []}
    )
    guard = PrivateAddressGuard(resolver)
    assert not await guard.blocks("https://app.acme.com/home")
    assert await guard.blocks("https://rebind.acme.com/")
    assert await guard.blocks("http://169.254.169.254/latest/meta-data")
    assert await guard.blocks("http://[::1]:4000/")
    assert not await guard.blocks("https://93.184.216.34/")
    assert await guard.blocks("https://unknown.example/")  # resolution failure: fail closed
    assert await guard.blocks("https://empty/")
    assert await guard.blocks("http:///nohost")
    assert not await guard.blocks("data:text/html,hi")
    assert not await guard.blocks("blob:https://app.acme.com/x")
    assert resolver.calls == ["app.acme.com", "rebind.acme.com", "unknown.example", "empty"]


async def test_guard_caches_resolutions_until_they_expire() -> None:
    now = [0.0]
    resolver = FakeResolver({"app.acme.com": ["93.184.216.34"]})
    guard = PrivateAddressGuard(resolver, cache_s=60, clock=lambda: now[0])
    await guard.blocks("https://app.acme.com/a")
    await guard.blocks("https://app.acme.com/b")
    assert resolver.calls == ["app.acme.com"]
    now[0] = 61
    resolver.answers["app.acme.com"] = ["10.0.0.1"]
    assert await guard.blocks("https://app.acme.com/c")
    assert resolver.calls == ["app.acme.com", "app.acme.com"]


async def test_guard_uses_the_system_resolver_by_default() -> None:
    assert await PrivateAddressGuard().blocks("http://localhost:4000/")


# ----- Chromium launch options (fake Playwright) -----


class FakePage:
    def __init__(self) -> None:
        self.handlers: list[str] = []

    def on(self, event: str, handler: Any) -> None:
        self.handlers.append(event)

    async def close(self) -> None:
        return None


class FakeContext:
    def __init__(self, kwargs: dict[str, Any]) -> None:
        self.kwargs = kwargs

    async def add_init_script(self, script: str) -> None:
        return None

    async def route(self, pattern: str, handler: Any) -> None:
        return None

    async def new_page(self) -> FakePage:
        return FakePage()

    def on(self, event: str, handler: Any) -> None:
        return None

    async def close(self) -> None:
        return None


@dataclass
class FakeBrowser:
    contexts: list[FakeContext] = field(default_factory=list)
    version: str = "1.0"

    async def new_context(self, **kwargs: Any) -> FakeContext:
        context = FakeContext(kwargs)
        self.contexts.append(context)
        return context

    async def close(self) -> None:
        return None


@dataclass
class FakeChromium:
    launches: list[dict[str, Any]] = field(default_factory=list)
    browser: FakeBrowser = field(default_factory=FakeBrowser)

    async def launch(self, **kwargs: Any) -> FakeBrowser:
        self.launches.append(kwargs)
        return self.browser


class FakePlaywright:
    def __init__(self) -> None:
        self.chromium = FakeChromium()

    async def stop(self) -> None:
        return None


@pytest.fixture
def fake_pw(monkeypatch: pytest.MonkeyPatch) -> FakePlaywright:
    pw = FakePlaywright()

    class Starter:
        async def start(self) -> FakePlaywright:
            return pw

    monkeypatch.setattr(runtime_module, "async_playwright", Starter)
    for name, value in SECRET_VARS.items():
        monkeypatch.setenv(name, value)
    return pw


def product_map() -> ProductMap:
    return SessionContext.model_validate(context_dict()).product_map()


def runtime(pm: ProductMap, guard: PrivateAddressGuard | None = None) -> BrowserRuntime:
    rules = Guardrails(pm.forbidden, pm.url_allowlist, pm.base_url, "widget")
    return BrowserRuntime(pm, rules, lambda kind, payload: None, private_guard=guard)


def assert_proxy_hardened(args: list[str]) -> None:
    """Loopback goes through the proxy; WebRTC and QUIC cannot leave outside it (review H1)."""
    assert "--proxy-bypass-list=<-loopback>" in args
    assert "--force-webrtc-ip-handling-policy=disable_non_proxied_udp" in args
    assert "--disable-quic" in args


def assert_no_secrets(env: dict[str, str]) -> None:
    assert not set(SECRET_VARS) & {k.upper() for k in env}


async def test_warm_host_launches_with_proxy_and_minimal_env(fake_pw: FakePlaywright) -> None:
    host = ChromiumHost(proxy_server=PROXY)
    await host.start()
    launch = fake_pw.chromium.launches[0]
    assert launch["proxy"] == {"server": PROXY, "bypass": "<-loopback>"}
    assert_proxy_hardened(launch["args"])
    assert_no_secrets(launch["env"])
    await host.close()


async def test_host_without_proxy_in_local_dev(fake_pw: FakePlaywright) -> None:
    await ChromiumHost().start()
    assert fake_pw.chromium.launches[0]["proxy"] is None
    args = fake_pw.chromium.launches[0]["args"]
    assert "--disable-quic" in args and not any(a.startswith("--proxy-bypass-list") for a in args)
    assert_no_secrets(fake_pw.chromium.launches[0]["env"])


async def test_session_context_authenticates_as_the_session(fake_pw: FakePlaywright) -> None:
    host = ChromiumHost(proxy_server=PROXY)
    await host.start()
    creds = ProxyCredentials(PROXY, str(SESSION_ID), TOKEN)
    rt = runtime(product_map())
    await rt.start(host=host, proxy=creds)
    session_context = fake_pw.chromium.browser.contexts[-1]
    assert session_context.kwargs["proxy"] == creds.playwright()
    await rt.restart_context()
    assert fake_pw.chromium.browser.contexts[-1].kwargs["proxy"] == creds.playwright()
    await rt.close()


async def test_own_and_xvfb_launches_use_proxy_and_minimal_env(fake_pw: FakePlaywright) -> None:
    creds = ProxyCredentials(PROXY, str(SESSION_ID), TOKEN)
    rt = runtime(product_map())
    await rt.start(proxy=creds)
    await rt.close()
    rt = runtime(product_map())
    await rt.start(display=":99")
    await rt.close()
    own, xvfb = fake_pw.chromium.launches
    assert own["proxy"] == {"server": PROXY, "bypass": "<-loopback>"}
    assert_proxy_hardened(own["args"])
    assert xvfb["proxy"] is None and xvfb["env"]["DISPLAY"] == ":99"
    for launch in (own, xvfb):
        assert_no_secrets(launch["env"])
    assert fake_pw.chromium.browser.contexts[0].kwargs["proxy"] == creds.playwright()
    assert fake_pw.chromium.browser.contexts[1].kwargs["proxy"] is None


# ----- request route -----


@dataclass
class FakeFrame:
    parent_frame: Any = None


@dataclass
class FakeRequest:
    url: str
    navigation: bool = False
    method: str = "GET"
    resource_type: str = "xhr"
    frame: FakeFrame = field(default_factory=FakeFrame)

    def is_navigation_request(self) -> bool:
        return self.navigation


@dataclass
class FakeRoute:
    fulfilled: list[int] = field(default_factory=list)
    continued: bool = False

    async def fulfill(self, status: int = 200, body: str = "", **_: Any) -> None:
        self.fulfilled.append(status)

    async def continue_(self) -> None:
        self.continued = True


async def test_route_refuses_private_addresses() -> None:
    pm = product_map()
    events: list[tuple[str, dict[str, Any]]] = []
    rules = Guardrails(pm.forbidden, ("http://fixture:4000/**", "http://10.0.0.5/**"), pm.base_url, "widget")
    resolver = FakeResolver({"fixture": ["93.184.216.34"]})
    rt = BrowserRuntime(
        pm,
        rules,
        lambda kind, payload: events.append((kind, payload)),
        private_guard=PrivateAddressGuard(resolver),
    )

    sub = FakeRoute()
    await rt._route(sub, FakeRequest("http://10.0.0.5/api"))  # type: ignore[arg-type]
    assert sub.fulfilled == [403]

    nav = FakeRoute()
    await rt._route(nav, FakeRequest("http://10.0.0.5/", navigation=True))  # type: ignore[arg-type]
    assert nav.fulfilled == [204] and rt.effects.blocked_navigation == "http://10.0.0.5/"

    ok = FakeRoute()
    await rt._route(ok, FakeRequest("http://fixture:4000/api"))  # type: ignore[arg-type]
    assert ok.continued and not ok.fulfilled
    assert [p["rule_id"] for k, p in events if k == "guardrail.blocked"] == [
        "private_address",
        "private_address",
    ]


async def test_route_without_guard_allows_private_hosts_in_dev() -> None:
    rt = runtime(product_map())
    route = FakeRoute()
    await rt._route(route, FakeRequest("http://fixture:4000/api"))  # type: ignore[arg-type]
    assert route.continued


# ----- session start (lifecycle) -----


@respx.mock
async def test_session_starts_the_browser_through_the_proxy(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)
    h.worker._d.egress_proxy_url = PROXY
    h.worker._d.egress_proxy_required = True
    assignment = AssignSession.model_validate(assignment_dict(egress_proxy_token=TOKEN))
    assert await run_with(h, assignment) == 0
    proxy = h.runtimes[0].started_with["proxy"]
    assert proxy == ProxyCredentials(PROXY, str(SESSION_ID), TOKEN)


@respx.mock
async def test_session_fails_without_a_proxy_outside_dev(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)
    h.worker._d.egress_proxy_required = True
    assignment = AssignSession.model_validate(assignment_dict(egress_proxy_token=TOKEN))
    await _expect_failed_session(h, assignment, "EGRESS_PROXY_REQUIRED")


@respx.mock
async def test_session_fails_when_the_assignment_has_no_token(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)
    h.worker._d.egress_proxy_url = PROXY
    assignment = AssignSession.model_validate(assignment_dict())
    await _expect_failed_session(h, assignment, "EGRESS_PROXY_TOKEN_MISSING")
