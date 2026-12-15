"""Explorer wiring with a real Chromium: job spec -> sign in -> crawl -> summarise -> draft map + diff report.

The job spec is what the control plane hands to an explore worker (ADR 0031: until the Orchestrator assigns
explore jobs it is a JSON file, `EXPLORE_JOB_FILE`). It carries the app settings, enabled forbidden rules and
the published map in the import format, never a credential: the credential is read by code from the secret
store with `credential_ref` (hard rule 4).
"""

from __future__ import annotations

import contextlib
import hashlib
import json
import time
from collections.abc import AsyncIterator, Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import structlog
from pydantic import BaseModel, ConfigDict, Field

from demo_agent import contracts as c
from demo_agent.browser.executor import ActionExecutor
from demo_agent.browser.guardrails import Guardrails, glob_to_regex
from demo_agent.browser.login import login
from demo_agent.browser.observation import BuiltObservation
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.explore.crawler import Explorer, PageVisit
from demo_agent.explore.diff import DiffReport, diff_maps, published_from_import
from demo_agent.explore.draft import build_document, page_infos
from demo_agent.explore.models import ExploreProgress, ImportDocument, PageSummary
from demo_agent.explore.progress import ProgressSink, ProgressTracker
from demo_agent.explore.replay import ReplayReport, playbooks_from_import, replay_playbooks
from demo_agent.explore.summarize import group_features, summarize_page
from demo_agent.knowledge.map_client import (
    ElementRule,
    ForbiddenRules,
    MapPage,
    ProductMap,
    RequestRule,
    UrlRule,
)
from demo_agent.providers.llm import LlmProvider
from demo_agent.providers.secrets import LoginCredential

log = structlog.get_logger(__name__)

SCREENSHOT_QUALITY = 70


class _Model(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class AppSpec(_Model):
    name: str
    base_url: str
    url_allowlist: tuple[str, ...]
    login_url_globs: tuple[str, ...] = ()
    home_marker: str = ""
    viewport_width: int = 1280
    viewport_height: int = 800


class ExploreJob(_Model):
    job_id: str
    tenant_id: str
    app_id: str
    kind: str = Field(default="explore", pattern="^(explore|playbook_replay)$")
    app: AppSpec
    credential_ref: str | None = None
    forbidden_rules: tuple[dict[str, Any], ...] = ()
    published_map: dict[str, Any] | None = None
    max_pages: int = Field(default=300, ge=1, le=5000)
    max_minutes: int = Field(default=120, ge=1, le=24 * 60)
    samples_per_pattern: int = Field(default=2, ge=1, le=10)


class ExploreStats(_Model):
    pages_visited: int
    patterns_found: int
    elapsed_s: float
    pages_per_hour: float
    guardrail_blocked: int
    refused_actions: int
    failed_actions: int
    stopped_reason: str
    summaries_source: dict[str, int]
    grouping_source: str


@dataclass
class ExploreOutcome:
    draft: ImportDocument
    diff: DiffReport | None
    stats: ExploreStats
    progress: ExploreProgress
    events: list[tuple[str, dict[str, Any]]] = field(default_factory=list)


def rules_from_import(raw_rules: tuple[dict[str, Any], ...]) -> ForbiddenRules:
    """Enabled rules of the import format as guardrail rules (positional ids `fr-<kind>-<n>`, as ADR 0021)."""
    elements: list[ElementRule] = []
    urls: list[UrlRule] = []
    requests: list[RequestRule] = []
    for n, rule in enumerate(raw_rules):
        pattern = rule.get("pattern") if isinstance(rule.get("pattern"), dict) else {}
        assert isinstance(pattern, dict)
        if rule.get("enabled", True) is False:
            continue
        kind, rid = rule.get("kind"), f"fr-{rule.get('kind')}-{n}"
        if kind == "element":
            elements.append(
                ElementRule(
                    id=rid,
                    role=pattern.get("role"),
                    name_regex=pattern.get("name_regex"),
                    testid=pattern.get("testid"),
                )
            )
        elif kind == "url" and isinstance(pattern.get("glob"), str):
            urls.append(UrlRule(id=rid, glob=pattern["glob"]))
        elif kind == "request" and isinstance(pattern.get("url_glob"), str):
            requests.append(
                RequestRule(id=rid, method=str(pattern.get("method", "*")), url_glob=pattern["url_glob"])
            )
    return ForbiddenRules(elements=tuple(elements), urls=tuple(urls), requests=tuple(requests))


def product_map_for(job: ExploreJob) -> ProductMap:
    """The map the runtime and guardrails need; pages come from the published map when there is one."""
    pages = []
    for p in (job.published_map or {}).get("pages") or []:
        if (
            isinstance(p, dict)
            and isinstance(p.get("page_key"), str)
            and isinstance(p.get("url_pattern"), str)
        ):
            pages.append(
                MapPage(key=p["page_key"], url_pattern=p["url_pattern"], title=str(p.get("title", "")))
            )
    return ProductMap(
        app_name=job.app.name,
        base_url=job.app.base_url.rstrip("/"),
        url_allowlist=job.app.url_allowlist,
        login_url_globs=job.app.login_url_globs,
        home_marker=job.app.home_marker,
        viewport_width=job.app.viewport_width,
        viewport_height=job.app.viewport_height,
        pages=tuple(pages),
        forbidden=rules_from_import(job.forbidden_rules),
    )


class ExecutorBrowser:
    """`ExploreBrowser` over the real action executor; screenshots go to `out_dir/screens/`."""

    def __init__(self, executor: ActionExecutor, runtime: BrowserRuntime, out_dir: Path) -> None:
        self._executor = executor
        self._runtime = runtime
        self._screens = out_dir / "screens"

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation:
        return await self._executor.observe(last_action)

    async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        return await self._executor.execute(tool, raw_args)

    async def screenshot(self, pattern: str) -> str | None:
        name = hashlib.sha256(pattern.encode()).hexdigest()[:16] + ".jpg"
        try:
            data = await self._runtime.page.screenshot(type="jpeg", quality=SCREENSHOT_QUALITY)
            self._screens.mkdir(parents=True, exist_ok=True)
            path = self._screens / name
            await _write_bytes(path, data)
        except Exception as exc:  # a missing screenshot must not stop the exploration
            log.warning("explore.screenshot_failed", reason=type(exc).__name__)
            return None
        return f"screens/{name}"


async def _write_bytes(path: Path, data: bytes) -> None:
    import asyncio

    await asyncio.to_thread(path.write_bytes, data)


@dataclass
class _Browser:
    runtime: BrowserRuntime
    executor: ActionExecutor
    guard: Guardrails
    product_map: ProductMap
    events: list[tuple[str, dict[str, Any]]]


@contextlib.asynccontextmanager
async def browser_session(
    job: ExploreJob, credential: LoginCredential | None, headless: bool = True
) -> AsyncIterator[_Browser]:
    product_map = product_map_for(job)
    events: list[tuple[str, dict[str, Any]]] = []

    def emit(event_type: str, payload: dict[str, Any]) -> None:
        events.append((event_type, payload))
        if event_type == "guardrail.blocked":
            log.warning("explore.guardrail_blocked", rule_id=payload.get("rule_id"), kind=payload.get("kind"))

    guard = Guardrails(product_map.forbidden, product_map.url_allowlist, product_map.base_url, "widget")
    runtime = BrowserRuntime(product_map, guard, emit)
    executor = ActionExecutor(runtime, guard, product_map, emit, show_typing=False)
    page = await runtime.start(headless=headless)
    try:
        if credential is not None:
            await login(page, product_map, credential)
        else:
            await page.goto(product_map.base_url, wait_until="load")
        await executor.observe()
        yield _Browser(runtime, executor, guard, product_map, events)
    finally:
        await runtime.close()


def login_matcher(product_map: ProductMap) -> Callable[[str], bool]:
    patterns = [glob_to_regex(g) for g in product_map.login_url_globs]
    return lambda url: any(p.fullmatch(url.split("?", 1)[0]) for p in patterns)


async def run_explore(
    job: ExploreJob,
    out_dir: Path,
    *,
    credential: LoginCredential | None,
    llm: LlmProvider | None = None,
    fast_model: str = "",
    strong_model: str = "",
    progress_sink: ProgressSink | None = None,
    headless: bool = True,
) -> ExploreOutcome:
    started = time.monotonic()
    tracker = ProgressTracker(job.max_pages, job.max_minutes * 60.0, progress_sink)
    summaries: dict[str, PageSummary] = {}
    async with browser_session(job, credential, headless) as b:

        async def on_new_pattern(visit: PageVisit) -> None:
            summaries[visit.pattern] = await summarize_page(llm, fast_model, visit)

        explorer = Explorer(
            ExecutorBrowser(b.executor, b.runtime, out_dir),
            b.guard,
            b.product_map.base_url,
            tracker,
            max_pages=job.max_pages,
            samples_per_pattern=job.samples_per_pattern,
            is_login_url=login_matcher(b.product_map),
            on_new_pattern=on_new_pattern,
        )
        report = await explorer.run()
        events = list(b.events)
    crawl_elapsed = time.monotonic() - started
    tracker.update(len(report.visits), len(report.by_pattern), 0, status="summarizing")
    first_visits = [visits[0] for visits in report.by_pattern.values()]
    infos, _ = page_infos(first_visits, summaries)
    features, playbooks, grouping = await group_features(llm, strong_model, infos)
    draft = build_document(
        first_visits,
        infos,
        features,
        playbooks,
        notes=f"Explorer draft (job {job.job_id}): {len(report.visits)} pages, {len(infos)} page patterns.",
        login_url_globs=job.app.login_url_globs,
        home_marker=job.app.home_marker or None,
    )
    diff = diff_maps(draft, published_from_import(job.published_map)) if job.published_map else None
    final = tracker.update(len(report.visits), len(report.by_pattern), 0, status="succeeded")
    sources: dict[str, int] = {}
    for s in summaries.values():
        sources[s.source] = sources.get(s.source, 0) + 1
    stats = ExploreStats(
        pages_visited=len(report.visits),
        patterns_found=len(report.by_pattern),
        elapsed_s=round(crawl_elapsed, 2),
        pages_per_hour=round(len(report.visits) / crawl_elapsed * 3600, 1) if crawl_elapsed > 0 else 0.0,
        guardrail_blocked=sum(1 for t, _ in events if t == "guardrail.blocked"),
        refused_actions=report.refused_actions,
        failed_actions=report.failed_actions,
        stopped_reason=report.stopped_reason,
        summaries_source=sources,
        grouping_source=grouping,
    )
    outcome = ExploreOutcome(draft=draft, diff=diff, stats=stats, progress=final, events=events)
    await write_outputs(outcome, out_dir)
    return outcome


async def write_outputs(outcome: ExploreOutcome, out_dir: Path) -> None:
    import asyncio

    def write() -> None:
        out_dir.mkdir(parents=True, exist_ok=True)
        (out_dir / "draft_map.json").write_text(
            json.dumps(outcome.draft.as_json(), indent=2, ensure_ascii=False), encoding="utf-8"
        )
        report = {
            "stats": outcome.stats.model_dump(mode="json"),
            "progress": outcome.progress.model_dump(mode="json"),
            "diff": outcome.diff.model_dump(mode="json") if outcome.diff else None,
            "diff_summary": outcome.diff.summary() if outcome.diff else None,
        }
        (out_dir / "report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")

    await asyncio.to_thread(write)


async def run_replay(
    job: ExploreJob, *, credential: LoginCredential | None, headless: bool = True
) -> ReplayReport:
    """Nightly replay of the published playbooks in `job.published_map`."""
    playbooks = playbooks_from_import(job.published_map or {})
    async with browser_session(job, credential, headless) as b:
        return await replay_playbooks(
            b.executor, playbooks, lambda t, p: b.events.append((t, p)), b.product_map.base_url + "/"
        )
