"""Browser runtime (04-worker.md section 2): one Chromium, one context, one session (hard rule 6).

Enforces hard rule 3 at the network layer too: main-frame navigations outside the allowlist are aborted,
forbidden request rules get a local 403, new tabs outside the allowlist are closed, downloads are cancelled.
"""

from __future__ import annotations

import contextlib
import os
from collections.abc import Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import structlog
from playwright.async_api import (
    Browser,
    BrowserContext,
    Dialog,
    Download,
    Page,
    Playwright,
    Request,
    Route,
    async_playwright,
)
from playwright.async_api import Error as PlaywrightError

from demo_agent.browser.guardrails import Guardrails, never_press_matches
from demo_agent.browser.waits import NetworkTracker
from demo_agent.knowledge.map_client import ProductMap

log = structlog.get_logger(__name__)

LAUNCH_ARGS = (
    "--disable-dev-shm-usage",
    "--no-first-run",
    "--disable-background-timer-throttling",
    "--disable-renderer-backgrounding",
    "--autoplay-policy=no-user-gesture-required",
    "--force-device-scale-factor=1",
)
OVERLAY_JS = (Path(__file__).parent / "overlay.js").read_text(encoding="utf-8")
# Navigations and link downloads; sub-resources (xhr, script, image, ...) pass straight through.
_DOWNLOAD_CAPABLE_TYPES = frozenset({"document", "other"})

EventSink = Callable[[str, dict[str, Any]], None]


@dataclass
class ActionSideEffects:
    """What the runtime blocked while the current action ran; the executor reads and resets it."""

    blocked_navigation: str | None = None
    blocked_popup: str | None = None
    cancelled_download: bool = False
    dialogs: list[str] = field(default_factory=list)


class BrowserRuntime:
    def __init__(self, product_map: ProductMap, guardrails: Guardrails, on_event: EventSink) -> None:
        self._map = product_map
        self._guardrails = guardrails
        self._emit = on_event
        self._pw: Playwright | None = None
        self._browser: Browser | None = None
        self._context: BrowserContext | None = None
        self._page: Page | None = None
        self.tracker = NetworkTracker()
        self.effects = ActionSideEffects()
        self.allow_confirm = False

    @property
    def page(self) -> Page:
        if self._page is None:
            raise RuntimeError("browser runtime not started")
        return self._page

    async def start(self, headless: bool = True, display: str | None = None) -> Page:
        """`display`: an X display (Xvfb) to run Chromium headed on, for the x11grab source (ADR 0003)."""
        self._pw = await async_playwright().start()
        if display is None:
            self._browser = await self._pw.chromium.launch(headless=headless, args=list(LAUNCH_ARGS))
        else:
            from demo_agent.browser.screencast import xvfb_launch_args

            size = (self._map.viewport_width, self._map.viewport_height)
            self._browser = await self._pw.chromium.launch(
                headless=False,
                args=[*LAUNCH_ARGS, *xvfb_launch_args(*size)],
                env={**os.environ, "DISPLAY": display},
            )
        self._context = await self._browser.new_context(
            viewport={"width": self._map.viewport_width, "height": self._map.viewport_height},
            accept_downloads=False,
            service_workers="block",
        )
        await self._context.add_init_script(OVERLAY_JS)
        await self._context.route("**/*", self._route)
        self._attach(await self._context.new_page())
        # Registered after the first tab exists: Playwright fires "page" for it before new_page() returns.
        self._context.on("page", self._on_new_page)
        return self.page

    async def close(self) -> None:
        for closer in (self._context, self._browser):
            if closer is not None:
                try:
                    await closer.close()
                except PlaywrightError:
                    log.warning("browser.close_failed")
        if self._pw is not None:
            await self._pw.stop()
        self._page = self._context = self._browser = self._pw = None

    def reset_effects(self) -> ActionSideEffects:
        previous, self.effects = self.effects, ActionSideEffects()
        return previous

    def _attach(self, page: Page) -> None:
        self._page = page
        self.tracker = NetworkTracker()
        self.tracker.attach(page)
        page.on("dialog", self._on_dialog)
        page.on("download", self._on_download)

    async def _route(self, route: Route, request: Request) -> None:
        decision = self._guardrails.check_request(request.method, request.url)
        if not decision.allowed:
            self._blocked(decision.rule_id or "request", "request", f"{request.method} {request.url}")
            await route.fulfill(status=403, body="Blocked by demo guardrails")
            return
        if request.is_navigation_request() and request.frame.parent_frame is None:
            nav = self._guardrails.check_url(request.url)
            if not nav.allowed:
                self.effects.blocked_navigation = request.url
                self._blocked(nav.rule_id or "url", "url", request.url)
                # 204 keeps the current document on screen; an abort would show Chromium's error page.
                await route.fulfill(status=204)
                return
        if request.resource_type in _DOWNLOAD_CAPABLE_TYPES:
            await self._continue_unless_attachment(route, request)
            return
        await route.continue_()

    async def _continue_unless_attachment(self, route: Route, request: Request) -> None:
        """Downloads are cancelled (hard rule 3). Chromium never raises a download event when downloads are
        disabled, so attachments are detected here from the response headers."""
        try:
            response = await route.fetch(max_redirects=0)
        except PlaywrightError:
            await route.abort("failed")  # never leave a request hanging
            return
        disposition = response.headers.get("content-disposition", "").lower()
        if disposition.startswith("attachment") or request.url.startswith("blob:"):
            self.effects.cancelled_download = True
            self._blocked("download", "download", request.url)
            await route.fulfill(status=204)
            return
        await route.fulfill(response=response)

    async def _on_new_page(self, page: Page) -> None:
        with contextlib.suppress(PlaywrightError):
            await page.wait_for_load_state("domcontentloaded", timeout=3000)
        if page is self._page:  # the context's own first tab also fires "page"
            return
        url = page.url
        if url not in ("", "about:blank") and self._guardrails.check_url(url).allowed:
            old = self._page
            self._attach(page)
            if old is not None:
                await old.close()
            return
        self.effects.blocked_popup = url or "about:blank"
        self._blocked("popup", "url", url or "about:blank")
        await page.close()

    async def _on_dialog(self, dialog: Dialog) -> None:
        self.effects.dialogs.append(dialog.type)
        # A benign-looking button can still ask "Delete all data?": the dialog text is checked too.
        risky = never_press_matches(dialog.message)
        if dialog.type == "confirm" and self.allow_confirm and not risky:
            await dialog.accept()
            return
        if risky:
            self._blocked("never_press", "dialog", dialog.message[:120])
        await dialog.dismiss()

    async def _on_download(self, download: Download) -> None:
        self.effects.cancelled_download = True
        self._blocked("download", "download", download.suggested_filename)
        try:
            await download.cancel()
        except PlaywrightError:
            log.debug("download.cancel_failed")

    def _blocked(self, rule_id: str, kind: str, target: str) -> None:
        self._emit("guardrail.blocked", {"rule_id": rule_id, "kind": kind, "target": target[:200]})
