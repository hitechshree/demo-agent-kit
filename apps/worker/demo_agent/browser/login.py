"""Password login (04-worker.md section 3). Credentials stay in this module and are never logged or returned.

Storage-state caching in Redis and SSO script replay arrive in task 1.5.
"""

from __future__ import annotations

import re

import structlog
from playwright.async_api import Error as PlaywrightError
from playwright.async_api import Page

from demo_agent.browser.guardrails import glob_to_regex
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.providers.secrets import LoginCredential

log = structlog.get_logger(__name__)

USER_FIELD = re.compile(r"email|user(name)?|login", re.IGNORECASE)  # Playwright needs flags, not (?i)
SUBMIT_BUTTON = re.compile(r"sign in|log in|login|continue", re.IGNORECASE)
LOGIN_TIMEOUT_MS = 10_000


class LoginFailedError(RuntimeError):
    """`LOGIN_FAILED`: the message never contains credentials."""


def _on_login_url(url: str, product_map: ProductMap) -> bool:
    return any(glob_to_regex(g).fullmatch(url.split("?", 1)[0]) for g in product_map.login_url_globs)


async def needs_login(page: Page, product_map: ProductMap) -> bool:
    if _on_login_url(page.url, product_map):
        return True
    return await page.locator("input[type=password]").first.is_visible()


async def login(page: Page, product_map: ProductMap, credential: LoginCredential) -> None:
    """Open the app and sign in if needed. Raises LoginFailedError."""
    try:
        await page.goto(product_map.base_url, wait_until="load", timeout=LOGIN_TIMEOUT_MS)
        if await needs_login(page, product_map):
            await page.get_by_role("textbox", name=USER_FIELD).first.fill(credential.username)
            await page.locator("input[type=password]").first.fill(credential.password)
            await page.get_by_role("button", name=SUBMIT_BUTTON).first.click()
            await page.wait_for_load_state("load", timeout=LOGIN_TIMEOUT_MS)
    except PlaywrightError as exc:
        log.warning("login.failed", reason=type(exc).__name__)
        raise LoginFailedError("login form not usable") from None
    if _on_login_url(page.url, product_map):
        raise LoginFailedError("still on the login page after submitting")
    if (
        product_map.home_marker
        and not await page.get_by_text(product_map.home_marker, exact=True).first.is_visible()
    ):
        raise LoginFailedError("home page marker not found after login")
    log.info("login.ok")
