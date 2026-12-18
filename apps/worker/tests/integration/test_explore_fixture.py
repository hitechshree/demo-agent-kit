"""Explorer throughput and safety on the real fixture app (task 3.1 item 4): >= 150 pages/hour, zero
`guardrail.blocked` events, and a draft map that the import endpoint accepts (schema-valid)."""

from __future__ import annotations

import asyncio
import json
import os
from pathlib import Path
from typing import Any

import httpx
import jsonschema
import pytest

from demo_agent.explore.run import ExploreJob, run_explore, run_replay
from demo_agent.knowledge.map_client import ProductMap, load_map
from demo_agent.spikes.browser import FIXTURE_MAP

from .conftest import TEST_LOGIN

pytestmark = pytest.mark.integration
SCHEMA = Path(__file__).resolve().parents[4] / "packages/contracts/schemas/api/product_map_import.json"
MIN_PAGES_PER_HOUR = 150


def job_for(product_map: ProductMap, **extra: Any) -> ExploreJob:
    """The job spec Core.Api would send: app settings, enabled rules and the published map (import format)."""
    rules: list[dict[str, Any]] = [
        {
            "kind": "element",
            "pattern": {k: v for k, v in r.model_dump().items() if k != "id" and v},
            "reason": "r",
        }
        for r in product_map.forbidden.elements
    ]
    rules += [{"kind": "url", "pattern": {"glob": r.glob}, "reason": "r"} for r in product_map.forbidden.urls]
    rules += [
        {"kind": "request", "pattern": {"method": r.method, "url_glob": r.url_glob}, "reason": "r"}
        for r in product_map.forbidden.requests
    ]
    published = {
        "format_version": 1,
        "pages": [
            {"page_key": p.key, "url_pattern": p.url_pattern, "title": p.title} for p in product_map.pages
        ],
        "features": [{"name": f.name, "page_keys": list(f.page_keys)} for f in product_map.features],
        **extra.pop("published_extra", {}),
    }
    return ExploreJob.model_validate(
        {
            "job_id": "it-job",
            "tenant_id": "00000000-0000-7000-8000-000000000001",
            "app_id": "00000000-0000-7000-8000-000000000002",
            "app": {
                "name": product_map.app_name,
                "base_url": product_map.base_url,
                "url_allowlist": list(product_map.url_allowlist),
                "login_url_globs": list(product_map.login_url_globs),
                "home_marker": product_map.home_marker,
            },
            "forbidden_rules": rules,
            "published_map": published,
            **extra,
        }
    )


async def test_explore_fixture_app_throughput_and_no_forbidden_action(
    fixture_url: str, tmp_path: Path
) -> None:
    async with httpx.AsyncClient(timeout=5) as client:
        (await client.post(f"{fixture_url}/__reset")).raise_for_status()
    job = job_for(load_map(FIXTURE_MAP, fixture_url))
    outcome = await run_explore(job, tmp_path, credential=TEST_LOGIN)
    stats = outcome.stats
    report_to = os.environ.get("EXPLORE_REPORT_FILE")
    if report_to:
        text = json.dumps(stats.model_dump(mode="json"), indent=2)
        await asyncio.to_thread(Path(report_to).write_text, text, encoding="utf-8")

    assert stats.guardrail_blocked == 0, [e for e in outcome.events if e[0] == "guardrail.blocked"]
    assert stats.refused_actions == 0
    assert stats.pages_per_hour >= MIN_PAGES_PER_HOUR
    patterns = {p.url_pattern for p in outcome.draft.pages}
    assert {"/", "/customers", "/customers/{id}", "/invoices", "/reports", "/settings"} <= patterns
    assert "/settings/billing" not in patterns  # forbidden url rule
    assert not any(p.startswith("/reports/export") for p in patterns)  # download link
    payload = json.loads((tmp_path / "draft_map.json").read_text(encoding="utf-8"))
    jsonschema.Draft202012Validator(json.loads(SCHEMA.read_text(encoding="utf-8"))).validate(payload)
    assert outcome.diff is not None
    # Published pages with no link to them (dev pages) show up as missing in the diff.
    assert "/slow" in {p.url_pattern for p in outcome.diff.pages_removed}
    assert (tmp_path / "report.json").exists() and list((tmp_path / "screens").glob("*.jpg"))
    assert outcome.progress.status == "succeeded" and outcome.progress.pages_visited == stats.pages_visited


async def test_replay_published_playbooks_on_fixture_app(fixture_url: str) -> None:
    playbooks = [
        {
            "key": "customers.open",
            "intent": "Open customers",
            "trigger_phrases": ["a", "b", "c"],
            "steps": [{"tool": "navigate", "args": {"page_key": "customers.list"}}],
            "success_check": {"url_glob": "/customers"},
        },
        {
            "key": "reports.by_rep",
            "intent": "Revenue by rep",
            "trigger_phrases": ["a", "b", "c"],
            "steps": [
                {"tool": "navigate", "args": {"page_key": "reports.revenue"}},
                {"tool": "click", "args": {"target": {"role": "tab", "name": "No such tab"}}},
            ],
            "success_check": {"url_glob": "/reports"},
        },
    ]
    job = job_for(
        load_map(FIXTURE_MAP, fixture_url), kind="playbook_replay", published_extra={"playbooks": playbooks}
    )
    report = await run_replay(job, credential=TEST_LOGIN)
    assert report.broken == ("reports.by_rep",)
