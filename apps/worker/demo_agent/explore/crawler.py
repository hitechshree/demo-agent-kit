"""Breadth-first explorer (04-worker.md section 15).

Read-only by construction:
- every navigation and click is a typed tool call through the action executor, which runs the guardrails
  (hard rules 1-3); the explorer additionally pre-filters candidates with the same guardrails so a blocked
  action is never even attempted (the throughput test asserts zero `guardrail.blocked` events);
- it follows links (any element with an `href`) and clicks tabs and menu items without an `href`; it never
  clicks plain buttons, never types and never submits a form;
- action-like names (export, download, create, save, ...) are skipped for in-page clicks, and export/download
  links are skipped too, on top of the never-press heuristic.
"""

from __future__ import annotations

import asyncio
import re
import time
from collections import deque
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from typing import Literal, Protocol
from urllib.parse import urljoin

import structlog

from demo_agent import contracts as c
from demo_agent.browser.guardrails import RATE_LIMIT_ACTIONS, RATE_LIMIT_WINDOW_S, Guardrails, normalize_url
from demo_agent.browser.observation import BuiltObservation, ElementRef
from demo_agent.explore.patterns import ID_SEGMENT, fingerprint, url_pattern
from demo_agent.explore.progress import ProgressTracker

log = structlog.get_logger(__name__)

LINK_ROLES = frozenset({"link", "button", "menuitem", "tab"})
IN_PAGE_ROLES = frozenset({"tab", "menuitem"})
MAX_REACH_STEPS = 40
REFUSED = frozenset({c.ErrorCode.FORBIDDEN, c.ErrorCode.NAVIGATION_BLOCKED, c.ErrorCode.PASSWORD_FIELD})
# Links that trigger an action rather than open a page.
ACTION_LINK = re.compile(r"\b(export|download|print|log ?out|sign ?out)\b", re.IGNORECASE)
# In-page controls (no href) that may change data: never clicked by the explorer.
ACTION_CONTROL = re.compile(
    r"\b(export|download|print|share|copy|duplicate|new|create|add|edit|save|submit|send|archive|import|"
    r"upload|approve|reject|publish|apply|confirm|run|start|stop|enable|disable|connect|sync|refresh)\b",
    re.IGNORECASE,
)


@dataclass(frozen=True)
class ReachStep:
    """One step of the path from the home page: open a literal page, or click an element by role + name."""

    kind: Literal["open", "click"]
    pattern: str = ""
    role: str = ""
    name: str = ""


@dataclass
class PageVisit:
    url: str
    pattern: str
    fingerprint: str
    title: str
    reach: tuple[ReachStep, ...]
    observation_text: str
    elements: tuple[tuple[str, str], ...]
    screenshot_ref: str | None = None
    views: list[str] = field(default_factory=list)


@dataclass(frozen=True)
class QueueItem:
    url: str
    reach: tuple[ReachStep, ...]
    depth: int


@dataclass
class CrawlReport:
    visits: list[PageVisit] = field(default_factory=list)
    by_pattern: dict[str, list[PageVisit]] = field(default_factory=dict)
    refused_actions: int = 0
    failed_actions: int = 0
    stopped_reason: str = "queue_empty"

    @property
    def patterns(self) -> list[str]:
        return list(self.by_pattern)


class ExploreBrowser(Protocol):
    """The action executor plus a screenshot hook, as the explorer sees it."""

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation: ...

    async def execute(self, tool: str, raw_args: dict[str, object]) -> c.ToolResult: ...

    async def screenshot(self, pattern: str) -> str | None: ...


NewPatternHook = Callable[[PageVisit], Awaitable[None]]
Sleep = Callable[[float], Awaitable[None]]
# Stay one action under the guardrail rate limit (10 in 5 s) so pacing, not a RATE_LIMITED refusal, slows us.
PACE_ACTIONS = RATE_LIMIT_ACTIONS - 1
PACE_MARGIN_S = 0.05


def is_literal(pattern: str) -> bool:
    return ID_SEGMENT not in pattern


def child_reach(parent: PageVisit, ref: ElementRef) -> tuple[ReachStep, ...]:
    """Shortest recorded path: open the parent directly when its URL is literal, then click the element."""
    if parent.pattern == "/":
        prefix: tuple[ReachStep, ...] = ()
    elif is_literal(parent.pattern):
        prefix = (ReachStep("open", pattern=parent.pattern),)
    else:
        prefix = parent.reach
    return (*prefix, ReachStep("click", role=ref.raw.role, name=ref.raw.name))[-MAX_REACH_STEPS:]


class Explorer:
    def __init__(
        self,
        browser: ExploreBrowser,
        guard: Guardrails,
        base_url: str,
        progress: ProgressTracker,
        *,
        max_pages: int = 300,
        samples_per_pattern: int = 2,
        max_in_page_clicks: int = 4,
        is_login_url: Callable[[str], bool] = lambda _: False,
        on_new_pattern: NewPatternHook | None = None,
        clock: Callable[[], float] = time.monotonic,
        sleep: Sleep = asyncio.sleep,
    ) -> None:
        self._browser = browser
        self._guard = guard
        self._base = base_url.rstrip("/")
        self._progress = progress
        self._max_pages = max_pages
        self._samples = samples_per_pattern
        self._max_in_page = max_in_page_clicks
        self._is_login_url = is_login_url
        self._on_new_pattern = on_new_pattern
        self._clock = clock
        self._sleep = sleep
        self._recent: deque[float] = deque()
        self._queue: deque[QueueItem] = deque()
        self._seen: set[str] = set()
        self._slots: dict[str, int] = {}
        self.report = CrawlReport()

    async def run(self) -> CrawlReport:
        start = normalize_url(self._base + "/", self._base + "/")
        if start is None:
            raise ValueError("base_url is not a valid http(s) URL")
        self._enqueue(start, (), 0)
        while self._queue:
            if len(self.report.visits) >= self._max_pages:
                self.report.stopped_reason = "page_cap"
                break
            if self._progress.budget_left() <= 0:
                self.report.stopped_reason = "time_budget"
                break
            item = self._queue.popleft()
            await self._visit(item)
            self._report_progress()
        self._report_progress()
        log.info(
            "explore.crawl_done",
            pages=len(self.report.visits),
            patterns=len(self.report.by_pattern),
            reason=self.report.stopped_reason,
        )
        return self.report

    def _report_progress(self) -> None:
        self._progress.update(len(self.report.visits), len(self.report.by_pattern), len(self._queue))

    def _enqueue(self, url: str, reach: tuple[ReachStep, ...], depth: int) -> None:
        if url in self._seen:
            return
        pattern = url_pattern(url)
        if self._slots.get(pattern, 0) >= self._samples:
            return
        self._seen.add(url)
        self._slots[pattern] = self._slots.get(pattern, 0) + 1
        self._queue.append(QueueItem(url, reach, depth))

    async def _pace(self) -> None:
        """Wait so at most PACE_ACTIONS actions fall in any guardrail rate window."""
        now = self._clock()
        while self._recent and now - self._recent[0] > RATE_LIMIT_WINDOW_S:
            self._recent.popleft()
        if len(self._recent) >= PACE_ACTIONS:
            await self._sleep(self._recent[0] + RATE_LIMIT_WINDOW_S + PACE_MARGIN_S - now)
            self._recent.popleft()
        self._recent.append(self._clock())

    async def _act(self, tool: str, args: dict[str, object]) -> c.ToolResult:
        await self._pace()
        result = await self._browser.execute(tool, args)
        if not result.ok:
            if result.error_code in REFUSED:
                self.report.refused_actions += 1
                log.warning("explore.action_refused", tool=tool, code=str(result.error_code))
            else:
                self.report.failed_actions += 1
        return result

    async def _visit(self, item: QueueItem) -> None:
        result = await self._act("navigate", {"url": item.url})
        if not result.ok:
            return
        built = await self._browser.observe()
        absolute = urljoin(self._base + "/", built.observation.url)
        if self._is_login_url(absolute):
            log.warning("explore.login_page_reached", pattern=url_pattern(absolute))
            self.report.failed_actions += 1
            return
        pattern = url_pattern(absolute)
        instances = self.report.by_pattern.setdefault(pattern, [])
        visit = PageVisit(
            url=built.observation.url,
            pattern=pattern,
            fingerprint=fingerprint(built.observation),
            title=built.observation.title,
            reach=item.reach,
            observation_text=built.text,
            elements=tuple(
                (e.role, e.name) for e in built.observation.elements if not e.blocked and e.name.strip()
            ),
        )
        self.report.visits.append(visit)
        if (
            len(instances) >= self._samples
        ):  # redirected onto a saturated pattern: count it, keep one sample set
            return
        instances.append(visit)
        if len(instances) == 1:
            visit.screenshot_ref = await self._browser.screenshot(pattern)
            if self._on_new_pattern is not None:
                await self._on_new_pattern(visit)
        self._expand_links(built, visit, item.depth)
        if len(instances) == 1:
            await self._click_in_page(built, visit, item)

    def _candidates(self, built: BuiltObservation) -> list[ElementRef]:
        out: list[ElementRef] = []
        for ref in sorted(built.refs.values(), key=lambda r: r.id):
            raw = ref.raw
            if raw.role not in LINK_ROLES or "disabled" in raw.states or not raw.name.strip():
                continue
            if self._guard.is_blocked(ref.target()):
                continue
            if raw.href:
                if ACTION_LINK.search(raw.name) or raw.download:
                    continue
                if not self._guard.check_url(raw.href).allowed:
                    continue
            elif raw.role not in IN_PAGE_ROLES or ACTION_CONTROL.search(raw.name):
                continue
            out.append(ref)
        return out

    def _expand_links(self, built: BuiltObservation, visit: PageVisit, depth: int) -> None:
        for ref in self._candidates(built):
            if not ref.raw.href:
                continue
            url = normalize_url(ref.raw.href, self._base + "/")
            if url is not None:
                self._enqueue(url, child_reach(visit, ref), depth + 1)

    async def _click_in_page(self, built: BuiltObservation, visit: PageVisit, item: QueueItem) -> None:
        """Tabs and menu items without a link: click each via the executor; record views and new URLs."""
        names = [(r.raw.role, r.raw.name) for r in self._candidates(built) if not r.raw.href]
        selected = {e.name for e in built.observation.elements if c.ElementState.selected in e.states}
        for role, name in [n for n in names if n[1] not in selected][: self._max_in_page]:
            if len(self.report.visits) >= self._max_pages or self._progress.budget_left() <= 0:
                return
            current = await self._browser.observe()
            ref = next((r for r in current.refs.values() if r.raw.role == role and r.raw.name == name), None)
            if ref is None or self._guard.is_blocked(ref.target()):
                continue
            before = current.observation.url
            result = await self._act("click", {"element_id": ref.id})
            if not result.ok:
                continue
            after = await self._browser.observe()
            if after.observation.url == before:
                visit.views.append(name)
                continue
            url = normalize_url(after.observation.url, self._base + "/")
            if url is not None and self._guard.check_url(url).allowed:
                self._enqueue(url, child_reach(visit, ref), item.depth + 1)
            back = await self._act("navigate", {"url": item.url})
            if not back.ok:
                return
