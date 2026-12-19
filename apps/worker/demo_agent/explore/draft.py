"""Draft product map in the import format of ADR 0021 (`POST /v1/apps/{id}/maps/import` takes it as is)."""

from __future__ import annotations

from collections.abc import Mapping, Sequence

from demo_agent.explore.crawler import PageVisit, ReachStep
from demo_agent.explore.models import (
    DraftFeature,
    DraftPage,
    DraftPlaybook,
    ImportDocument,
    PageSummary,
    Step,
)
from demo_agent.explore.summarize import PageInfo

MAX_NOTES = 2000


def unique_keys(patterns: Sequence[str], summaries: Mapping[str, PageSummary]) -> dict[str, str]:
    """pattern -> page_key, unique per map (`customers.detail`, `customers.detail_2`, ...)."""
    taken: set[str] = set()
    out: dict[str, str] = {}
    for pattern in patterns:
        base = summaries[pattern].page_key
        key, n = base, 2
        while key in taken:
            key, n = f"{base}_{n}", n + 1
        taken.add(key)
        out[pattern] = key
    return out


def reach_steps(reach: Sequence[ReachStep], key_by_pattern: Mapping[str, str]) -> tuple[Step, ...]:
    """Tool steps from the home page: `navigate {page_key}` for literal pages, else `click {target}`."""
    steps: list[Step] = []
    for step in reach:
        if step.kind == "open":
            key = key_by_pattern.get(step.pattern)
            if key is None:
                return ()  # the opened page was not mapped (e.g. saturated): no reliable path
            steps.append(Step(tool="navigate", args={"page_key": key}))
        else:
            steps.append(Step(tool="click", args={"target": {"role": step.role, "name": step.name[:200]}}))
    return tuple(steps[:40])


def page_infos(
    first_visits: Sequence[PageVisit], summaries: Mapping[str, PageSummary]
) -> tuple[list[PageInfo], dict[str, str]]:
    key_by_pattern = unique_keys([v.pattern for v in first_visits], summaries)
    infos = [
        PageInfo(
            page_key=key_by_pattern[v.pattern],
            url_pattern=v.pattern,
            title=summaries[v.pattern].title,
            purpose=summaries[v.pattern].purpose,
            key_elements=summaries[v.pattern].key_elements,
            feature_candidates=summaries[v.pattern].feature_candidates,
            reach=reach_steps(v.reach, key_by_pattern),
        )
        for v in first_visits
    ]
    return infos, key_by_pattern


def build_document(
    first_visits: Sequence[PageVisit],
    infos: Sequence[PageInfo],
    features: Sequence[DraftFeature],
    playbooks: Sequence[DraftPlaybook],
    *,
    notes: str,
    app_summary: str | None = None,
    login_url_globs: Sequence[str] = (),
    home_marker: str | None = None,
) -> ImportDocument:
    screenshots = {v.pattern: v.screenshot_ref for v in first_visits}
    pages = tuple(
        DraftPage(
            page_key=i.page_key,
            url_pattern=i.url_pattern,
            title=i.title,
            purpose=i.purpose,
            reach_steps=i.reach,
            key_elements=i.key_elements,
            screenshot_ref=screenshots.get(i.url_pattern),
        )
        for i in infos
    )
    return ImportDocument(
        notes=notes[:MAX_NOTES],
        app_summary=app_summary,
        login_url_globs=tuple(login_url_globs),
        home_marker=home_marker,
        pages=pages,
        features=tuple(features),
        playbooks=tuple(playbooks),
    )
