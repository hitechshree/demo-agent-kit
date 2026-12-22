"""Browser crash detection and recovery for the live agent (04-worker.md section 14, ADR 0030).

`crashed()` is checked before and after every observation and action (`brain.ReloginBrowser`). A page
that crashed (Playwright `crash` event) or was closed is recovered by `recover(say)`: "One moment,
reloading", a new browser context with the login saved after sign-in (a silent re-login when there is
none or it expired), then the last URL the agent was on.
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable
from typing import Any, Protocol

import structlog
from playwright.async_api import Page

from demo_agent.browser.login import needs_login
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.session.recovery import recover_browser

log = structlog.get_logger(__name__)

RELOAD_TIMEOUT_MS = 15_000


class RestartableRuntime(Protocol):
    @property
    def page(self) -> Page: ...

    async def restart_context(self, storage_state: dict[str, Any] | None = None) -> Page: ...

    async def storage_state(self) -> dict[str, Any]: ...


class BrowserWatch:
    def __init__(
        self,
        runtime: RestartableRuntime,
        product_map: ProductMap,
        relogin: Callable[[], Awaitable[None]],
    ) -> None:
        self._rt = runtime
        self._map = product_map
        self._relogin = relogin
        self._snapshot: dict[str, Any] | None = None
        self._watched: Page | None = None
        self._crashed = False
        self.last_url = product_map.base_url

    async def save_login(self) -> None:
        """Keep the signed-in storage state for a crash (memory only; never logged or sent)."""
        try:
            self._snapshot = await self._rt.storage_state()
        except Exception as exc:  # recovery then logs in again
            log.warning("browser.snapshot_failed", reason=type(exc).__name__)

    def crashed(self) -> bool:
        page = self._rt.page
        if page is not self._watched:
            self._watched, self._crashed = page, False
            page.on("crash", self._on_crash)
        if self._crashed or page.is_closed():
            return True
        if page.url.startswith(("http://", "https://")):
            self.last_url = page.url
        return False

    def _on_crash(self, _page: Page) -> None:
        self._crashed = True

    async def recover(self, say: Callable[[str], Awaitable[None]]) -> None:
        await recover_browser(
            relaunch=self._relaunch,
            restore_state=self._has_snapshot,
            open_url=self._open,
            relogin=self._relogin,
            say=say,
            last_url=self.last_url,
        )

    async def _relaunch(self) -> None:
        await self._rt.restart_context(self._snapshot)

    async def _has_snapshot(self) -> bool:
        return self._snapshot is not None

    async def _open(self, url: str) -> None:
        page = self._rt.page
        await page.goto(url, wait_until="load", timeout=RELOAD_TIMEOUT_MS)
        if await needs_login(page, self._map):  # the saved login expired: sign in silently, then go back
            await self._relogin()
            await self.save_login()
            await self._rt.page.goto(url, wait_until="load", timeout=RELOAD_TIMEOUT_MS)
