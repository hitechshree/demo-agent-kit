"""Task 1.5 against the real fixture app: cached sign-in, warm Chromium host, recording, sandbox reset."""

from __future__ import annotations

from pathlib import Path
from typing import Any
from uuid import uuid4

import fakeredis
import httpx
import pytest

from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import needs_login, sign_in
from demo_agent.browser.runtime import BrowserRuntime, ChromiumHost
from demo_agent.knowledge.map_client import load_map
from demo_agent.session.reset import ResetFailedError, reset_sandbox
from demo_agent.session.storage_state import StateCipher, StorageStateCache
from demo_agent.spikes.browser import FIXTURE_MAP
from tests.integration.conftest import TEST_LOGIN


async def test_sign_in_saves_then_restores_the_login(fixture_url: str, tmp_path: Path) -> None:
    product_map = load_map(FIXTURE_MAP, base_url=fixture_url)
    cipher = StateCipher("integration-state-key-0123456789abcdef")
    cache = StorageStateCache(fakeredis.FakeAsyncRedis(), cipher)
    version = cipher.credential_version("dev/fixture/login", TEST_LOGIN)
    app_id = uuid4()
    host = ChromiumHost()
    await host.start()
    assert host.version
    events: list[tuple[str, dict[str, Any]]] = []
    try:
        guard = Guardrails(product_map.forbidden, product_map.url_allowlist, product_map.base_url, "widget")
        first = BrowserRuntime(product_map, guard, lambda t, p: events.append((t, p)))
        await first.start(host=host, record_dir=tmp_path)
        assert await sign_in(first, product_map, TEST_LOGIN, cache, app_id, version) is False
        assert not await needs_login(first.page, product_map)
        video = first.video_path()
        await first.close()
        recording = await video
        assert recording is not None and recording.is_file() and recording.stat().st_size > 0

        second = BrowserRuntime(product_map, guard, lambda t, p: None)
        await second.start(host=host)
        assert await sign_in(second, product_map, TEST_LOGIN, cache, app_id, version) is True
        assert not await needs_login(second.page, product_map)
        await second.close()
        assert host.browser is not None and host.browser.is_connected()  # the runtime did not close the host
    finally:
        await host.close()


async def test_fixture_reset_hook(fixture_url: str) -> None:
    """The local fixture app serves plain http on loopback: only dev environments may call it
    (main.py passes allow_private_hooks for DEV_ENVIRONMENTS); elsewhere the https rule refuses it."""
    async with httpx.AsyncClient() as client:
        with pytest.raises(ResetFailedError, match="https"):
            await reset_sandbox("http_hook", f"{fixture_url}/__reset", client)
        hook = f"{fixture_url}/__reset"
        assert await reset_sandbox("http_hook", hook, client, allow_private=True) == "http_hook"
