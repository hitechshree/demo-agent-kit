"""Nightly playbook replay (task 3.1 item 3): run every published playbook once and report breakages.

Replays go through the same `PlaybookRunner` and action executor as live demos, with guardrails, and without
LLM recovery: a step that only passes with recovery is reported as broken, because the deterministic path no
longer matches the app. Replays of playbooks that type or select change sandbox data, so the app's sandbox
reset (`reset_method`) should run after a replay job (ADR 0031).
"""

from __future__ import annotations

from collections.abc import Mapping, Sequence
from typing import Any

import structlog
from pydantic import BaseModel, ConfigDict, ValidationError

from demo_agent.agent.playbooks import BrowserActions, EventSink, Playbook, PlaybookRunner

log = structlog.get_logger(__name__)


class ReplayResult(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    key: str
    ok: bool
    failed_step: int | None = None
    reason: str = ""


class ReplayReport(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    results: tuple[ReplayResult, ...] = ()

    @property
    def broken(self) -> tuple[str, ...]:
        return tuple(r.key for r in self.results if not r.ok)


def playbooks_from_import(document: Mapping[str, Any]) -> list[Playbook]:
    """Published playbooks of an import/export document (ADR 0021); invalid entries are skipped and logged."""
    out: list[Playbook] = []
    for raw in document.get("playbooks") or []:
        if not isinstance(raw, dict):
            continue
        try:
            out.append(Playbook.model_validate({**raw, "id": raw.get("key")}))
        except ValidationError:
            log.warning("replay.playbook_invalid", key=str(raw.get("key"))[:120])
    return out


async def replay_playbooks(
    browser: BrowserActions,
    playbooks: Sequence[Playbook],
    emit: EventSink,
    home_url: str,
) -> ReplayReport:
    """Each playbook starts from the home page, as in a demo."""
    runner = PlaybookRunner(browser=browser, emit=emit)
    results: list[ReplayResult] = []
    for playbook in playbooks:
        await browser.execute("navigate", {"url": home_url})
        outcome = await runner.run(playbook)
        results.append(
            ReplayResult(
                key=playbook.id, ok=outcome.ok, failed_step=outcome.failed_step, reason=outcome.reason
            )
        )
        log.info("replay.playbook_done", key=playbook.id, ok=outcome.ok, failed_step=outcome.failed_step)
    return ReplayReport(results=tuple(results))
