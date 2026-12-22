"""Action executor (04-worker.md section 7).

validate -> resolve -> guardrail -> cursor -> act -> settle -> result.
"""

from __future__ import annotations

import asyncio
import math
import re
import time
from collections.abc import Awaitable, Callable
from dataclasses import replace
from typing import Any
from urllib.parse import urljoin

import structlog
from playwright.async_api import Error as PlaywrightError
from playwright.async_api import Locator
from playwright.async_api import TimeoutError as PlaywrightTimeoutError
from pydantic import BaseModel, ValidationError

from demo_agent import contracts as c
from demo_agent.browser import observation as obs_mod
from demo_agent.browser.guardrails import Action, ActionTarget, Guardrails
from demo_agent.browser.locators import ElementNotFoundError, resolve
from demo_agent.browser.observation import BuiltObservation, ElementRef, RawSnapshot
from demo_agent.browser.runtime import BrowserRuntime, EventSink
from demo_agent.browser.waits import settle
from demo_agent.knowledge.map_client import ProductMap

log = structlog.get_logger(__name__)

ACTION_TIMEOUT_MS = 3000
NAV_TIMEOUT_MS = 5000
SHOW_TYPING_MAX_CHARS = 40
MAX_MESSAGE = 300
PAGE_CHANGE_RATIO = 0.3

ARGS_MODELS: dict[str, type[BaseModel]] = {
    "navigate": c.NavigateArgs,
    "click": c.ClickArgs,
    "type_text": c.TypeTextArgs,
    "select_option": c.SelectOptionArgs,
    "scroll": c.ScrollArgs,
    "hover": c.HoverArgs,
    "highlight": c.HighlightArgs,
    "wait": c.WaitArgs,
    "observe": c.ObserveArgs,
}
GUIDANCE: dict[c.ErrorCode, str] = {
    c.ErrorCode.ELEMENT_NOT_FOUND: "Element gone; call observe and pick again.",
    c.ErrorCode.ELEMENT_NOT_VISIBLE: "Scroll or close the overlay first.",
    c.ErrorCode.ELEMENT_DISABLED: "This control is disabled; explain why or try another path.",
    c.ErrorCode.NAVIGATION_BLOCKED: "That page is outside the demo; do not retry.",
    c.ErrorCode.FORBIDDEN: (
        "This action is not allowed in demos; tell the buyer briefly and offer something else."
    ),
    c.ErrorCode.TIMEOUT: "Page is slow; wait or retry once.",
    c.ErrorCode.PASSWORD_FIELD: "Never type into password fields.",
    c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL: "This tool is only available in meetings.",
    c.ErrorCode.RATE_LIMITED: "Slow down: one action at a time.",
    c.ErrorCode.INTERNAL: "Something went wrong; try another way.",
}


TEXT_ROLES = frozenset({"textbox", "searchbox", "spinbutton"})
DEFAULT_SCROLL_PX = 600
LIVE_CHECKED_TOOLS = frozenset({"click", "type_text", "hover"})
ALT_NAME_ROLES = ("button", "link", "menuitem", "tab", "option", "checkbox", "radio", "switch")
# Reads the element's current name-like attributes; values of text fields are never read.
LIVE_TARGET_JS = """(el, altRoles) => {
  const clean = (s) => (s || '').replace(/\\s+/g, ' ').trim().slice(0, 120) || null;
  const role = el.getAttribute('role') || '';
  const tag = el.tagName;
  const buttonLike = altRoles.includes(role) || ['A', 'BUTTON', 'SUMMARY'].includes(tag);
  const inputType = tag === 'INPUT' ? (el.getAttribute('type') || 'text').toLowerCase() : null;
  return {
    aria: clean(el.getAttribute('aria-label')),
    text: buttonLike ? clean(el.textContent) : null,
    title: clean(el.getAttribute('title')),
    value: ['button', 'submit', 'reset'].includes(inputType) ? clean(el.value) : null,
    href: tag === 'A' && el.href ? el.href : null,
    download: tag === 'A' && el.hasAttribute('download'),
    type: inputType,
    autocomplete: el.getAttribute('autocomplete'),
  };
}"""
_ID_RE = re.compile(r"^\s*\[?\s*(\d+)\s*\]?\s*$")


def normalize_args(raw: dict[str, Any]) -> dict[str, Any]:
    """Accept `"[12]"` / `"12"` for element_id (small models copy the bracketed id from the observation)."""
    value = raw.get("element_id")
    if isinstance(value, str) and (match := _ID_RE.match(value)):
        return {**raw, "element_id": int(match.group(1))}
    return raw


class ToolFailure(Exception):
    def __init__(self, code: c.ErrorCode, detail: str = "") -> None:
        super().__init__(detail)
        self.code = code
        self.detail = detail


def _result(
    ok: bool,
    message: str,
    started: int,
    *,
    code: c.ErrorCode | None = None,
    page_changed: bool = False,
    new_url: str | None = None,
    data: Any = None,
) -> c.ToolResult:
    if len(message) > MAX_MESSAGE:
        message = message[: MAX_MESSAGE - 3] + "..."
    return c.ToolResult(
        ok=ok,
        message=message,
        page_changed=page_changed,
        new_url=new_url,
        error_code=code,
        duration_ms=(time.monotonic_ns() - started) // 1_000_000,
        data=data,
    )


def failure(code: c.ErrorCode, started: int, detail: str = "") -> c.ToolResult:
    text = f"{detail} {GUIDANCE.get(code, '')}".strip() if detail else GUIDANCE.get(code, "Failed.")
    return _result(False, text, started, code=code)


class ActionExecutor:
    def __init__(self, runtime: BrowserRuntime, guardrails: Guardrails, product_map: ProductMap,
                 emit: EventSink, show_typing: bool = True, *, cursor_scale: float = 1.0,
                 highlight_font_px: int | None = None, after_change_ms: int = 0) -> None:  # fmt: skip
        # Readability (04-worker.md 12.6, meeting/readability.py): slower cursor, larger labels, a pause after
        # a page change so a meeting audience sees the new screen before the narration.
        self._cursor_scale = cursor_scale
        self._highlight_font_px = highlight_font_px
        self._after_change_ms = after_change_ms
        self._rt = runtime
        self._guard = guardrails
        self._map = product_map
        self._emit = emit
        self._show_typing = show_typing
        self._generation = 0
        self._cursor = (0.0, 0.0)
        self.latest: BuiltObservation | None = None

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation:
        self._generation += 1
        raw = await self._rt.page.evaluate(obs_mod.COLLECT_JS, {"generation": self._generation})
        built = obs_mod.build(
            RawSnapshot.model_validate(raw), self._map, self._guard.is_blocked, self._generation, last_action
        )
        self.latest = built
        return built

    async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        started = time.monotonic_ns()
        try:
            return await self._execute(tool, raw_args, started)
        except ToolFailure as exc:
            return failure(exc.code, started, exc.detail)
        except PlaywrightError as exc:
            # First line only: Playwright call logs can echo typed text.
            log.warning("executor.playwright_error", tool=tool, error=str(exc).splitlines()[0][:160])
            return failure(c.ErrorCode.INTERNAL, started)
        except Exception as exc:  # a tool call must never end the session
            log.error("executor.unexpected_error", tool=tool, error=type(exc).__name__)
            return failure(c.ErrorCode.INTERNAL, started)

    async def _execute(self, tool: str, raw_args: dict[str, Any], started: int) -> c.ToolResult:
        model = ARGS_MODELS.get(tool)
        if model is None:
            raise ToolFailure(c.ErrorCode.INVALID_ARGS, f"Unknown browser tool {tool}.")
        try:
            args = model.model_validate(normalize_args(raw_args))
        except ValidationError as exc:
            first = exc.errors()[0]
            field = ".".join(str(p) for p in first["loc"]) or "arguments"
            raise ToolFailure(c.ErrorCode.INVALID_ARGS, f"Invalid {field}: {first['msg']}.") from None
        ref = self._ref(getattr(args, "element_id", None))
        url = self._navigate_url(args) if isinstance(args, c.NavigateArgs) else None
        decision = self._guard.check(
            Action(
                tool=tool,
                target=ref.target() if ref else None,
                url=url,
                submit=bool(getattr(args, "submit", False)),
            )
        )
        if not decision.allowed:
            self._emit(
                "guardrail.blocked", {"rule_id": decision.rule_id, "kind": decision.kind, "target": tool}
            )
            code = decision.error_code or c.ErrorCode.FORBIDDEN
            return failure(code, started, f"Blocked: {decision.reason}.")
        if tool == "observe":
            built = await self.observe()
            return _result(True, f"Observed {built.observation.url} ({len(built.refs)} elements).", started)
        if tool == "wait":
            await asyncio.sleep(args.ms / 1000)  # type: ignore[attr-defined]
            return _result(True, f"Waited {args.ms} ms.", started)  # type: ignore[attr-defined]
        return await self._act(tool, args, ref, url, started)

    def _ref(self, element_id: int | None) -> ElementRef | None:
        if element_id is None:
            return None
        ref = self.latest.refs.get(element_id) if self.latest else None
        if ref is None:
            raise ToolFailure(
                c.ErrorCode.ELEMENT_NOT_FOUND, f"No element [{element_id}] in the latest observation."
            )
        if "disabled" in ref.raw.states:
            raise ToolFailure(c.ErrorCode.ELEMENT_DISABLED, f'"{ref.raw.name}" is disabled.')
        return ref

    def _navigate_url(self, args: c.NavigateArgs) -> str:
        if (args.page_key is None) == (args.url is None):
            raise ToolFailure(c.ErrorCode.INVALID_ARGS, "Give exactly one of page_key or url.")
        if args.page_key is not None:
            page = self._map.page_by_key(args.page_key)
            if page is None:
                keys = ", ".join(p.key for p in self._map.pages if "{" not in p.url_pattern)
                raise ToolFailure(
                    c.ErrorCode.INVALID_ARGS, f"Unknown page_key {args.page_key}. Valid: {keys}."
                )
            if "{" in page.url_pattern:
                raise ToolFailure(
                    c.ErrorCode.INVALID_ARGS, f"{args.page_key} needs an id; open it from a list."
                )
            return urljoin(self._map.base_url + "/", page.url_pattern.lstrip("/"))
        return urljoin(self._map.base_url + "/", args.url or "")

    async def _act(self, tool: str, args: BaseModel, ref: ElementRef | None, url: str | None,
                   started: int) -> c.ToolResult:  # fmt: skip
        page = self._rt.page
        before_url = page.url
        before_ids = self._fingerprint(self.latest)
        before_dialogs = self.latest.observation.dialogs if self.latest else []
        self._rt.reset_effects()
        self._rt.allow_confirm = True
        try:
            summary = await self._dispatch(tool, args, ref, url)
        except ElementNotFoundError:
            raise ToolFailure(c.ErrorCode.ELEMENT_NOT_FOUND) from None
        except PlaywrightTimeoutError:
            if self._rt.effects.blocked_navigation or self._rt.effects.cancelled_download:
                summary = ""
            else:
                raise ToolFailure(c.ErrorCode.ELEMENT_NOT_VISIBLE if ref else c.ErrorCode.TIMEOUT) from None
        except PlaywrightError:
            if not (self._rt.effects.blocked_navigation or self._rt.effects.cancelled_download):
                raise
            summary = ""
        finally:
            self._rt.allow_confirm = False
        settled = await settle(self._rt.page, self._rt.tracker)
        effects = self._rt.reset_effects()
        built = await self.observe()
        if effects.cancelled_download:
            return failure(
                c.ErrorCode.FORBIDDEN, started, "Downloads are disabled in the demo; the file was not saved."
            )
        if effects.blocked_navigation or effects.blocked_popup:
            return failure(
                c.ErrorCode.NAVIGATION_BLOCKED, started, "That link leads outside the demo; it was blocked."
            )
        changed = (
            self._rt.page.url != before_url
            or built.observation.dialogs != before_dialogs
            or self._changed_ratio(before_ids, self._fingerprint(built)) > PAGE_CHANGE_RATIO
        )
        if changed and self._after_change_ms > 0:
            await asyncio.sleep(self._after_change_ms / 1000)
        new_url = obs_mod.relative_url(self._rt.page.url) if self._rt.page.url != before_url else None
        message = summary + self._screen_summary(built, changed)
        if not settled:
            return _result(True, message + " The page is still loading.", started, code=c.ErrorCode.TIMEOUT,
                           page_changed=changed, new_url=new_url)  # fmt: skip
        return _result(True, message, started, page_changed=changed, new_url=new_url)

    async def _dispatch(self, tool: str, args: Any, ref: ElementRef | None, url: str | None) -> str:
        page = self._rt.page
        if tool == "navigate":
            await page.goto(url or "", wait_until="load", timeout=NAV_TIMEOUT_MS)
            return "Navigated."
        if tool == "scroll" and ref is None:
            amount = args.amount_px or DEFAULT_SCROLL_PX
            delta = -amount if args.direction == c.ScrollDirection.up else amount
            await page.mouse.wheel(0, delta)
            return f"Scrolled {'up' if delta < 0 else 'down'} {abs(delta)} px."
        assert ref is not None  # every remaining tool requires element_id (schema)
        loc = await resolve(page, ref)
        await loc.scroll_into_view_if_needed(timeout=ACTION_TIMEOUT_MS)
        if tool in LIVE_CHECKED_TOOLS:
            live = await self._live_target(loc, ref)
            self._enforce(Action(tool=tool, target=live, submit=bool(getattr(args, "submit", False))))
        name = ref.raw.name
        handlers: dict[str, Callable[[], Awaitable[str]]] = {
            "scroll": lambda: self._noop(f'Scrolled to "{name}".'),
            "highlight": lambda: self._highlight(loc, args.label, args.seconds, name),
            "hover": lambda: self._pointer(loc, "hover", name),
            "click": lambda: self._pointer(loc, "click", name),
            "type_text": lambda: self._type(loc, ref, args.text, args.submit),
            "select_option": lambda: self._select(loc, ref, args.value),
        }
        return await handlers[tool]()

    @staticmethod
    async def _noop(message: str) -> str:
        return message

    async def _move_cursor(self, loc: Locator) -> tuple[float, float] | None:
        box = await loc.bounding_box()
        if box is None:
            raise ToolFailure(c.ErrorCode.ELEMENT_NOT_VISIBLE)
        x, y = box["x"] + box["width"] / 2, box["y"] + box["height"] / 2
        distance = math.dist(self._cursor, (x, y))
        duration = min(700.0, max(250.0, distance * 0.6)) * self._cursor_scale
        await self._rt.page.evaluate(
            "(a) => window.__demoAgentOverlay && window.__demoAgentOverlay.moveCursor(a.x, a.y, a.ms)",
            {"x": x, "y": y, "ms": duration},
        )
        self._cursor = (x, y)
        return x, y

    async def _pointer(self, loc: Locator, kind: str, name: str) -> str:
        point = await self._move_cursor(loc)
        if kind == "hover":
            await loc.hover(timeout=ACTION_TIMEOUT_MS)
            return f'Hovered "{name}".'
        if point:
            await self._rt.page.evaluate(
                "(p) => window.__demoAgentOverlay && window.__demoAgentOverlay.ripple(p[0], p[1])",
                list(point),
            )
        await loc.click(timeout=ACTION_TIMEOUT_MS)
        return f'Clicked "{name}".'

    async def _type(self, loc: Locator, ref: ElementRef, text: str, submit: bool) -> str:
        if ref.raw.role not in TEXT_ROLES:
            hint = " Use select_option." if ref.raw.role in ("combobox", "listbox") else ""
            raise ToolFailure(
                c.ErrorCode.INVALID_ARGS, f'"{ref.raw.name}" is a {ref.raw.role}, not a text field.{hint}'
            )
        await self._move_cursor(loc)
        editable = await loc.evaluate("(el) => el.isContentEditable")
        if editable or (self._show_typing and len(text) <= SHOW_TYPING_MAX_CHARS):
            await loc.fill("", timeout=ACTION_TIMEOUT_MS)
            await loc.press_sequentially(
                text, delay=35 if self._show_typing else 0, timeout=ACTION_TIMEOUT_MS * 4
            )
        else:
            await loc.fill(text, timeout=ACTION_TIMEOUT_MS)
        if submit:
            await loc.press("Enter", timeout=ACTION_TIMEOUT_MS)
        return f'Typed "{text[:60]}" into "{ref.raw.name}"{" and submitted" if submit else ""}.'

    def _enforce(self, action: Action) -> None:
        """Guardrail re-check right before acting; a deny emits guardrail.blocked and fails the tool."""
        decision = self._guard.check_live(action)
        if decision.allowed:
            return
        self._emit(
            "guardrail.blocked", {"rule_id": decision.rule_id, "kind": decision.kind, "target": action.tool}
        )
        raise ToolFailure(decision.error_code or c.ErrorCode.FORBIDDEN, f"Blocked: {decision.reason}.")

    @staticmethod
    async def _live_target(loc: Locator, ref: ElementRef) -> ActionTarget:
        """The element as it is now: its text or href may have changed since the observation."""
        live: dict[str, Any] = await loc.evaluate(LIVE_TARGET_JS, list(ALT_NAME_ROLES))
        snapshot = ref.target()
        alt = tuple(
            n for n in (live.get("aria"), live.get("text"), live.get("title"), live.get("value")) if n
        )
        return replace(
            snapshot,
            href=live.get("href"),
            download=bool(live.get("download")),
            input_type=live.get("type"),
            autocomplete=live.get("autocomplete"),
            alt_names=tuple(dict.fromkeys((*snapshot.alt_names, *alt))),
        )

    async def _select(self, loc: Locator, ref: ElementRef, value: str) -> str:
        name = ref.raw.name
        options: list[list[str]] = (
            await loc.evaluate(
                "(el) => el.options ? Array.from(el.options).map(o => [o.label.trim(), o.value]) : null"
            )
            or []
        )
        wanted = value.strip().lower()
        match = next((o for o in options if o[0].lower() == wanted), None) or next(
            (o for o in options if o[1].lower() == wanted), None
        )
        if match is None:
            labels = ", ".join(o[0] for o in options[:8]) or "none"
            raise ToolFailure(
                c.ErrorCode.INVALID_ARGS, f'No option "{value}" in "{name}". Options: {labels}.'
            )
        self._enforce(Action(tool="select_option", target=ref.target(), option_label=match[0]))
        await self._move_cursor(loc)
        await loc.select_option(value=match[1], timeout=ACTION_TIMEOUT_MS)
        return f'Selected "{match[0]}" in "{name}".'

    async def _highlight(self, loc: Locator, label: str | None, seconds: int, name: str) -> str:
        box = await loc.bounding_box()
        if box is None:
            raise ToolFailure(c.ErrorCode.ELEMENT_NOT_VISIBLE)
        await self._rt.page.evaluate(
            "(a) => window.__demoAgentOverlay && window.__demoAgentOverlay.highlight(a.b, a.l, a.s, a.f)",
            {
                "b": [box["x"], box["y"], box["width"], box["height"]],
                "l": label or "",
                "s": seconds,
                "f": self._highlight_font_px,
            },
        )
        return f'Highlighted "{name}".'

    @staticmethod
    def _fingerprint(built: BuiltObservation | None) -> set[tuple[str, str]]:
        if built is None:
            return set()
        return {(e.role, e.name) for e in built.observation.elements}

    @staticmethod
    def _changed_ratio(before: set[tuple[str, str]], after: set[tuple[str, str]]) -> float:
        union = before | after
        return len(before ^ after) / len(union) if union else 0.0

    @staticmethod
    def _screen_summary(built: BuiltObservation, changed: bool) -> str:
        o = built.observation
        if not changed:
            return ""
        where = f" Now on {o.page_key or o.url}"
        heading = next((e.name for e in o.elements if e.role == "heading"), None)
        dialog = f' A dialog "{o.dialogs[0]}" is open.' if o.dialogs else ""
        return f"{where}{f': {heading}' if heading else ''}.{dialog}"
