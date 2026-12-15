"""Locator resolution (04-worker.md section 5). Turns an observation id into exactly one Playwright Locator.

Order: (1) the element captured at observation time (same generation, still attached), matched against
(2) role + exact name, (3) data-testid / data-demo, (4) exact text for links and buttons.
If the captured element is still attached but none of 2-4 identify it uniquely, a transient
attribute is set on it as a last resort.
"""

from __future__ import annotations

import json
from typing import Any, Literal, cast, get_args

from playwright.async_api import ElementHandle, Locator, Page
from playwright.async_api import Error as PlaywrightError

from demo_agent.browser.observation import ElementRef

_TRANSIENT_ATTR = "data-demo-agent-target"
AriaRole = Literal[
    "button", "link", "textbox", "searchbox", "combobox", "listbox", "option", "checkbox", "radio", "switch",
    "tab", "menuitem", "slider", "spinbutton", "table", "heading", "dialog", "alert", "img",
]  # fmt: skip
_ROLES: frozenset[str] = frozenset(get_args(AriaRole))


class ElementNotFoundError(LookupError):
    """The element from the observation no longer exists."""


async def _captured_handle(page: Page, ref: ElementRef) -> ElementHandle | None:
    handle = await page.evaluate_handle(
        """(a) => { const r = window.__demoAgentRefs; if (!r || r.gen !== a.gen) return null;
                    const el = r.els[a.idx]; return el && el.isConnected ? el : null; }""",
        {"gen": ref.generation, "idx": ref.raw.idx},
    )
    element = handle.as_element()
    if element is None:
        await handle.dispose()
    return element


async def _match(loc: Locator, handle: ElementHandle | None) -> Locator | None:
    try:
        handles = await loc.element_handles()
    except PlaywrightError:
        return None
    if handle is None:
        return loc if len(handles) == 1 else None
    for i, candidate in enumerate(handles):
        if await candidate.evaluate("(a, b) => a === b", handle):
            return loc.nth(i) if len(handles) > 1 else loc
    return None


def _candidates(page: Page, ref: ElementRef) -> list[Locator]:
    raw = ref.raw
    out: list[Locator] = []
    if raw.role in _ROLES and raw.name:
        out.append(page.get_by_role(cast(Any, raw.role), name=raw.name, exact=True))
    if raw.testid:
        # json.dumps yields a valid, escaped CSS string, so page-controlled ids cannot inject selectors.
        out.append(page.get_by_test_id(raw.testid).or_(page.locator(f"[data-demo={json.dumps(raw.testid)}]")))
    if raw.role in ("link", "button") and raw.name:
        out.append(page.get_by_text(raw.name, exact=True))
    return out


async def resolve(page: Page, ref: ElementRef) -> Locator:
    handle = await _captured_handle(page, ref)
    for candidate in _candidates(page, ref):
        matched = await _match(candidate, handle)
        if matched is not None:
            return matched
    if handle is None:
        raise ElementNotFoundError(f"element {ref.id} is gone")
    marker = f"{ref.generation}-{ref.id}"
    await handle.evaluate("(el, m) => el.setAttribute('data-demo-agent-target', m)", marker)
    return page.locator(f'[{_TRANSIENT_ATTR}="{marker}"]')
