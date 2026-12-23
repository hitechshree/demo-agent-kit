"""Browser runtime (04-worker.md section 2): one Chromium, one context, one session (hard rule 6).

Enforces hard rule 3 at the network layer too: main-frame navigations outside the allowlist are aborted,
forbidden request rules get a local 403, new tabs outside the allowlist are closed, downloads are cancelled.
Egress (ADR 0044): with a proxy, Chromium leaves only through the egress proxy as this session; requests to
private addresses are refused here as a second layer; Chromium never inherits the worker's environment.
"""

from __future__ import annotations

import asyncio
import contextlib
from collections.abc import Awaitable, Callable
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
    ProxySettings,
    Request,
    Route,
    async_playwright,
)
from playwright.async_api import Error as PlaywrightError

from demo_agent.browser.egress import PrivateAddressGuard, ProxyCredentials, browser_env, browser_proxy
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
    # Egress hardening (ADR 0044, review H1): nothing may leave outside the HTTP proxy. WebRTC may not use
    # non-proxied UDP and QUIC/HTTP3 (UDP) is off, so every request is TCP through the proxy (if configured).
    "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
    "--webrtc-ip-handling-policy=disable_non_proxied_udp",
    "--disable-quic",
)
# Chromium bypasses a proxy for localhost/127.0.0.1/[::1] by default; "<-loopback>" removes that implicit
# rule so a target page cannot reach the worker pod's own loopback services. Only with a proxy.
PROXY_BYPASS_ARGS = ("--proxy-bypass-list=<-loopback>",)


def launch_args(proxied: bool, *extra: str) -> list[str]:
    """Chromium flags; with a proxy, loopback goes through it too."""
    return [*LAUNCH_ARGS, *(PROXY_BYPASS_ARGS if proxied else ()), *extra]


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


class ChromiumHost:
    """Chromium launched once per worker in `warming`, before the session is known (04-worker.md section 1).

    The session's context is created later by `BrowserRuntime.start(host=...)`; the host closes the browser
    at exit.
    """

    def __init__(self, proxy_server: str | None = None) -> None:
        """`proxy_server`: EGRESS_PROXY_URL. Chromium needs a browser-level proxy for per-context proxies; the
        session context then authenticates with its own credentials (`BrowserRuntime.start(proxy=...)`)."""
        self._pw: Playwright | None = None
        self._proxy_server = proxy_server or None
        self.browser: Browser | None = None

    @property
    def version(self) -> str:
        return self.browser.version if self.browser is not None else ""

    async def start(self, headless: bool = True) -> Browser:
        try:
            self._pw = await async_playwright().start()
            self.browser = await self._pw.chromium.launch(
                headless=headless,
                args=launch_args(bool(self._proxy_server)),
                env=browser_env(),
                proxy=browser_proxy(self._proxy_server) if self._proxy_server else None,
            )
            # Warm the browser process with a throwaway context, as the spec's "create empty context".
            warm = await self.browser.new_context()
            await warm.close()
        except BaseException:  # including the warm-up timeout's cancellation: never leave Playwright running
            await asyncio.shield(self.close())
            raise
        return self.browser

    async def close(self) -> None:
        try:
            if self.browser is not None:
                with contextlib.suppress(Exception):
                    await self.browser.close()
        finally:
            if self._pw is not None:
                with contextlib.suppress(Exception):
                    await self._pw.stop()
            self.browser = None
            self._pw = None


class BrowserRuntime:
    def __init__(
        self,
        product_map: ProductMap,
        guardrails: Guardrails,
        on_event: EventSink,
        *,
        private_guard: PrivateAddressGuard | None = None,
    ) -> None:
        """`private_guard`: refuse requests to private addresses (on outside local/dev/test, ADR 0044)."""
        self._map = product_map
        self._guardrails = guardrails
        self._emit = on_event
        self._private_guard = private_guard
        self._proxy: ProxyCredentials | None = None
        self._pw: Playwright | None = None
        self._browser: Browser | None = None
        self._context: BrowserContext | None = None
        self._page: Page | None = None
        self._owns_browser = True
        self._record_dir: Path | None = None
        self.tracker = NetworkTracker()
        self.effects = ActionSideEffects()
        self.allow_confirm = False

    @property
    def page(self) -> Page:
        if self._page is None:
            raise RuntimeError("browser runtime not started")
        return self._page

    async def start(
        self,
        headless: bool = True,
        display: str | None = None,
        *,
        host: ChromiumHost | None = None,
        storage_state: dict[str, Any] | None = None,
        record_dir: Path | None = None,
        proxy: ProxyCredentials | None = None,
    ) -> Page:
        """`display`: an X display (Xvfb) to run Chromium headed on, for the x11grab source (ADR 0003).

        `host`: an already launched Chromium (the worker's warm browser), which this runtime does not close.
        `storage_state`: a cached login to restore. `record_dir`: record the session video there (webm).
        `proxy`: the session's egress proxy credentials (every context of this runtime uses them).
        """
        self._record_dir = record_dir
        self._proxy = proxy
        launch_proxy: ProxySettings | None = browser_proxy(proxy.server) if proxy is not None else None
        if host is not None and host.browser is not None:
            self._browser = host.browser
            self._owns_browser = False
        elif display is None:
            self._pw = await async_playwright().start()
            self._browser = await self._pw.chromium.launch(
                headless=headless,
                args=launch_args(launch_proxy is not None),
                env=browser_env(),
                proxy=launch_proxy,
            )
        else:
            from demo_agent.browser.screencast import xvfb_launch_args

            self._pw = await async_playwright().start()
            size = (self._map.viewport_width, self._map.viewport_height)
            self._browser = await self._pw.chromium.launch(
                headless=False,
                args=launch_args(launch_proxy is not None, *xvfb_launch_args(*size)),
                env=browser_env({"DISPLAY": display}),
                proxy=launch_proxy,
            )
        await self._new_context(storage_state)
        return self.page

    async def _new_context(self, storage_state: dict[str, Any] | None) -> None:
        assert self._browser is not None
        size: Any = {"width": self._map.viewport_width, "height": self._map.viewport_height}
        self._context = await self._browser.new_context(
            viewport=size,
            accept_downloads=False,
            service_workers="block",
            storage_state=storage_state,  # type: ignore[arg-type]
            record_video_dir=self._record_dir,
            record_video_size=size if self._record_dir is not None else None,
            proxy=self._proxy.playwright() if self._proxy is not None else None,
        )
        await self._context.add_init_script(OVERLAY_JS)
        await self._context.route("**/*", self._route)
        self._attach(await self._context.new_page())
        # Registered after the first tab exists: Playwright fires "page" for it before new_page() returns.
        self._context.on("page", self._on_new_page)

    async def storage_state(self) -> dict[str, Any]:
        """Cookies and local storage of the session context (for the encrypted login cache)."""
        if self._context is None:
            raise RuntimeError("browser runtime not started")
        return dict(await self._context.storage_state())

    async def restart_context(self, storage_state: dict[str, Any] | None = None) -> Page:
        """Browser crash recovery: a fresh context (same browser), optionally with a restored login."""
        if self._context is not None:
            with contextlib.suppress(PlaywrightError):
                await self._context.close()
        self._context = self._page = None
        await self._new_context(storage_state)
        return self.page

    async def start_recording(self, record_dir: Path) -> Page:
        """Record from here on: a fresh context with the signed-in state and video on, back on the home
        page. Called after login so the recording never shows the login form (hard rule 4)."""
        state = await self.storage_state()
        self._record_dir = record_dir
        page = await self.restart_context(state)
        await page.goto(self._map.base_url, wait_until="load")
        return page

    def video_path(self) -> Awaitable[Path | None]:
        """The recording of the current page. Call before `close()` and await after it (the file is complete
        only once the context closes)."""
        video = self._page.video if self._page is not None else None

        async def resolve() -> Path | None:
            return Path(await video.path()) if video is not None else None

        return resolve()

    async def close(self) -> None:
        closers = (self._context, self._browser) if self._owns_browser else (self._context,)
        for closer in closers:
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
        if self._private_guard is not None and await self._private_guard.blocks(request.url):
            await self._refuse_private(route, request)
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

    async def _refuse_private(self, route: Route, request: Request) -> None:
        """A host resolving to a private/loopback/link-local/ULA address (SSRF into cluster or metadata)."""
        self._blocked("private_address", "url", request.url)
        if request.is_navigation_request() and request.frame.parent_frame is None:
            self.effects.blocked_navigation = request.url
            await route.fulfill(status=204)
            return
        await route.fulfill(status=403, body="Blocked by demo guardrails")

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
