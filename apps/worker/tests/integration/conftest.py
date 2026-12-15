"""Integration fixtures: a private fixture-app process and a logged-in browser session per test."""

from __future__ import annotations

import os
import shutil
import socket
import subprocess
import time
from collections.abc import AsyncIterator, Iterator
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import httpx
import pytest

from demo_agent.browser.executor import ActionExecutor
from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import login
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.knowledge.map_client import ProductMap, load_map
from demo_agent.providers.secrets import LoginCredential
from demo_agent.spikes.browser import FIXTURE_MAP

FIXTURE_APP = Path(__file__).resolve().parents[3] / "fixture-app"
# Throwaway credentials that exist only inside this test process's fixture app.
TEST_LOGIN = LoginCredential(username="it@fixture.test", password="integration-only-password")


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


@pytest.fixture(scope="session")
def fixture_url() -> Iterator[str]:
    node = shutil.which("node")
    if node is None or not (FIXTURE_APP / "src" / "main.ts").exists():
        pytest.skip("node or apps/fixture-app not available")
    port = _free_port()
    env = {
        **os.environ,
        "PORT": str(port),
        "FIXTURE_USER": TEST_LOGIN.username,
        "FIXTURE_PASS": TEST_LOGIN.password,
    }
    proc = subprocess.Popen(
        [node, "src/main.ts"], cwd=FIXTURE_APP, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
    )
    url = f"http://127.0.0.1:{port}"
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        try:
            if httpx.get(f"{url}/health", timeout=1).status_code == 200:
                break
        except httpx.HTTPError:
            time.sleep(0.2)
    else:
        proc.kill()
        pytest.fail("fixture app did not start")
    yield url
    proc.terminate()
    proc.wait(timeout=10)


@dataclass
class Session:
    product_map: ProductMap
    runtime: BrowserRuntime
    executor: ActionExecutor
    events: list[tuple[str, dict[str, Any]]] = field(default_factory=list)

    def element_id(self, role: str, name: str) -> int:
        assert self.executor.latest is not None
        for ref in self.executor.latest.refs.values():
            if ref.raw.role == role and ref.raw.name == name:
                return ref.id
        raise AssertionError(f"{role} {name!r} not in observation:\n{self.executor.latest.text}")

    async def go(self, path: str) -> None:
        await self.runtime.page.goto(self.product_map.base_url + path, wait_until="load")
        await self.executor.observe()


@pytest.fixture
async def session(fixture_url: str) -> AsyncIterator[Session]:
    async with httpx.AsyncClient(timeout=5) as client:
        (await client.post(f"{fixture_url}/__reset")).raise_for_status()
    product_map = load_map(FIXTURE_MAP, fixture_url)
    events: list[tuple[str, dict[str, Any]]] = []
    guard = Guardrails(product_map.forbidden, product_map.url_allowlist, product_map.base_url, "widget")
    runtime = BrowserRuntime(product_map, guard, lambda t, p: events.append((t, p)))
    executor = ActionExecutor(
        runtime, guard, product_map, lambda t, p: events.append((t, p)), show_typing=False
    )
    page = await runtime.start()
    await login(page, product_map, TEST_LOGIN)
    await executor.observe()
    try:
        yield Session(product_map, runtime, executor, events)
    finally:
        await runtime.close()
