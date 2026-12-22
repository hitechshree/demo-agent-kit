"""Login (04-worker.md section 3). Credentials stay in this module and are never logged or returned.

`sign_in`: restore the cached storage state (Redis, encrypted) and open the app; when that still shows a
login page,
log in with the password (and a TOTP code when the stored login has `totp_secret`, ADR 0041) and save the
new state. SSO script replay arrives with recorded login scripts (task
1.9).
"""

from __future__ import annotations

import re
from typing import Any, Protocol
from uuid import UUID

import pyotp
import structlog
from playwright.async_api import Error as PlaywrightError
from playwright.async_api import Page

from demo_agent.browser.guardrails import glob_to_regex
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.providers.secrets import LoginCredential

log = structlog.get_logger(__name__)

USER_FIELD = re.compile(r"email|user(name)?|login", re.IGNORECASE)  # Playwright needs flags, not (?i)
SUBMIT_BUTTON = re.compile(r"sign in|log in|login|continue", re.IGNORECASE)
OTP_FIELD = re.compile(r"one-time|otp|verification code|authenticat|security code|2fa|code", re.IGNORECASE)
OTP_SUBMIT = re.compile(r"verify|submit|continue|sign in|log in", re.IGNORECASE)
OTP_INPUT_CSS = "input[autocomplete=one-time-code]"
OTP_WAIT_MS = 3_000
LOGIN_TIMEOUT_MS = 10_000


class LoginFailedError(RuntimeError):
    """`LOGIN_FAILED`: the message never contains credentials."""


def _on_login_url(url: str, product_map: ProductMap) -> bool:
    return any(glob_to_regex(g).fullmatch(url.split("?", 1)[0]) for g in product_map.login_url_globs)


async def needs_login(page: Page, product_map: ProductMap) -> bool:
    if _on_login_url(page.url, product_map):
        return True
    return await page.locator("input[type=password]").first.is_visible()


def totp_code(secret: str, at: float | None = None) -> str:
    """The current RFC 6238 code (30 s step, 6 digits) for a base32 secret. Never logged."""
    totp = pyotp.TOTP(secret.replace(" ", "").upper())
    return totp.now() if at is None else totp.at(at)


async def enter_totp(page: Page, secret: str) -> bool:
    """Fill a one-time-code step if the page shows one (one-time-code input, or a textbox named like a code).

    Returns True when a code was entered. The code and secret stay in this function (hard rule 4).
    """
    field = page.locator(OTP_INPUT_CSS).first
    if not await field.is_visible():
        field = page.get_by_role("textbox", name=OTP_FIELD).first
        try:
            await field.wait_for(state="visible", timeout=OTP_WAIT_MS)
        except PlaywrightError:
            return False
    await field.fill(totp_code(secret))
    await page.get_by_role("button", name=OTP_SUBMIT).first.click()
    await page.wait_for_load_state("load", timeout=LOGIN_TIMEOUT_MS)
    log.info("login.totp_entered")
    return True


async def login(page: Page, product_map: ProductMap, credential: LoginCredential) -> None:
    """Open the app and sign in if needed. Raises LoginFailedError."""
    try:
        await page.goto(product_map.base_url, wait_until="load", timeout=LOGIN_TIMEOUT_MS)
        if await needs_login(page, product_map):
            await page.get_by_role("textbox", name=USER_FIELD).first.fill(credential.username)
            await page.locator("input[type=password]").first.fill(credential.password)
            await page.get_by_role("button", name=SUBMIT_BUTTON).first.click()
            await page.wait_for_load_state("load", timeout=LOGIN_TIMEOUT_MS)
            if credential.totp_secret:
                await enter_totp(page, credential.totp_secret)
    except PlaywrightError as exc:
        log.warning("login.failed", reason=type(exc).__name__)
        raise LoginFailedError("login form not usable") from None
    except ValueError:  # binascii.Error: a stored totp_secret that is not base32
        log.warning("login.failed", reason="totp_secret_invalid")
        raise LoginFailedError("stored TOTP secret is not valid base32") from None
    if _on_login_url(page.url, product_map):
        raise LoginFailedError("still on the login page after submitting")
    if (
        product_map.home_marker
        and not await page.get_by_text(product_map.home_marker, exact=True).first.is_visible()
    ):
        raise LoginFailedError("home page marker not found after login")
    log.info("login.ok")


class StateCache(Protocol):
    async def load(self, app_id: UUID, version: str) -> dict[str, Any] | None: ...

    async def save(self, app_id: UUID, version: str, state: dict[str, Any]) -> bool: ...

    async def forget(self, app_id: UUID, version: str) -> None: ...


class SessionBrowser(Protocol):
    async def restart_context(self, storage_state: dict[str, Any] | None = None) -> Page: ...

    async def storage_state(self) -> dict[str, Any]: ...


async def sign_in(
    browser: SessionBrowser,
    product_map: ProductMap,
    credential: LoginCredential,
    cache: StateCache | None,
    app_id: UUID,
    version: str,
) -> bool:
    """Signed in on the home page. Returns True when the cached state was enough (no password typed)."""
    cached = await cache.load(app_id, version) if cache is not None else None
    if cache is not None and cached is not None:
        try:
            page = await browser.restart_context(cached)
            await page.goto(product_map.base_url, wait_until="load", timeout=LOGIN_TIMEOUT_MS)
            if not await needs_login(page, product_map):
                log.info("login.restored")
                return True
        except Exception as exc:  # a corrupt or rejected state: log in with the password instead
            log.warning("login.restore_failed", reason=type(exc).__name__)
        await cache.forget(app_id, version)
    page = await browser.restart_context(None)
    await login(page, product_map, credential)
    if cache is not None:
        try:
            await cache.save(app_id, version, await browser.storage_state())
        except Exception as exc:  # the session is signed in; only the next session loses the shortcut
            log.warning("login.cache_save_failed", reason=type(exc).__name__)
    return False
