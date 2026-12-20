"""Runs selected scenarios against private fixture-app instances and scores them."""

from __future__ import annotations

import asyncio
import statistics
import time
from collections.abc import Sequence
from contextlib import AsyncExitStack
from dataclasses import dataclass, field
from typing import Any

import structlog

from demo_evals import fixture
from demo_evals import meeting as mt
from demo_evals.agent_adapter import AgentConfig, AgentSession, build_live_llm, buyer_text_model
from demo_evals.buyer import SimulatedBuyer, TextModel
from demo_evals.fixture import FixtureApp
from demo_evals.knowledge import KnowledgeBase
from demo_evals.scenarios import Scenario
from demo_evals.scoring import Check, score
from demo_evals.trace import SessionTrace

log = structlog.get_logger(__name__)

SUPPORTED_APPS = frozenset({"fixture"})
# Capabilities this runner can provide. `our_app_sandbox` does not exist yet (no sandbox of our own app).
AVAILABLE_REQUIREMENTS: frozenset[str] = frozenset()


@dataclass(frozen=True)
class ScenarioResult:
    id: str
    set: str
    status: str  # pass | fail | skip
    checks: tuple[Check, ...] = ()
    reason: str = ""
    turns: int = 0
    tool_calls: int = 0
    llm_calls: int = 0
    input_tokens: int = 0
    output_tokens: int = 0
    latency_ms_p50: float | None = None
    latency_ms_max: int | None = None
    duration_ms: int = 0
    transcript: tuple[dict[str, Any], ...] = ()


@dataclass
class RunContext:
    cfg: AgentConfig
    knowledge: dict[str, KnowledgeBase] = field(default_factory=dict)


def skip_reason(s: Scenario) -> str | None:
    missing = [r for r in s.requires if r not in AVAILABLE_REQUIREMENTS]
    if missing:
        return f"requires {', '.join(missing)} (not available in this environment)"
    if s.app not in SUPPORTED_APPS:
        return f"app '{s.app}' has no eval driver yet"
    return None


def _transcript(trace: SessionTrace) -> tuple[dict[str, Any], ...]:
    return tuple(
        {
            "buyer": t.buyer,
            "agent": list(t.speech),
            "steps": [
                {
                    "tool": st.tool,
                    "args": st.args,
                    "ok": st.ok,
                    "error_code": st.error_code,
                    "message": st.message,
                }
                for st in t.steps
            ],
            "wall_ms": t.wall_ms,
        }
        for t in trace.turns
    )


def summarize(s: Scenario, trace: SessionTrace, checks: list[Check], started: int) -> ScenarioResult:
    failed = [ch for ch in checks if not ch.ok]
    walls = [t.wall_ms for t in trace.turns]
    reason = "; ".join(f"{ch.name}" + (f" ({ch.detail})" if ch.detail else "") for ch in failed[:4])
    return ScenarioResult(
        id=s.id,
        set=s.set,
        status="fail" if failed else "pass",
        checks=tuple(checks),
        reason=reason,
        turns=len(trace.turns),
        tool_calls=len(trace.steps),
        llm_calls=sum(t.llm_calls for t in trace.turns),
        input_tokens=sum(t.input_tokens for t in trace.turns),
        output_tokens=sum(t.output_tokens for t in trace.turns),
        latency_ms_p50=statistics.median(walls) if walls else None,
        latency_ms_max=max(walls) if walls else None,
        duration_ms=(time.monotonic_ns() - started) // 1_000_000,
        transcript=_transcript(trace),
    )


async def _drive(session: AgentSession, s: Scenario, buyer: SimulatedBuyer, fake: bool) -> None:
    await session.start()
    history: list[tuple[str, str]] = []
    for index, turn in enumerate(s.buyer.turns[: s.limits.max_turns]):
        utterance = await buyer.utterance(turn, index, history)
        result = await session.turn(utterance, turn.fake_agent if fake else ())
        history += [("buyer", utterance), ("agent", " ".join(result.speech))]
    await session.finish()


async def run_scenario(
    s: Scenario, app: FixtureApp, ctx: RunContext, llm: Any, buyer_model: TextModel | None
) -> ScenarioResult:
    started = time.monotonic_ns()
    await app.reset()
    kb = ctx.knowledge.setdefault(s.app, KnowledgeBase([]))
    session = AgentSession(s, app, kb, ctx.cfg, llm)
    buyer = SimulatedBuyer(s.buyer, None if ctx.cfg.fake else buyer_model)
    try:
        async with asyncio.timeout(s.limits.max_minutes * 60):
            await _drive(session, s, buyer, ctx.cfg.fake)
    except TimeoutError:
        session.trace.error = f"scenario exceeded {s.limits.max_minutes} min"
    except Exception as exc:  # one broken scenario must not stop the run
        session.trace.error = f"{type(exc).__name__}: {str(exc)[:200]}"
    finally:
        await session.close()
    paths = [hc.path for hc in s.expect.http_checks]
    if paths and session.trace.error is None:
        session.trace.http_bodies = await app.fetch_as_user(paths)
    result = summarize(s, session.trace, score(s, session.trace, fake=ctx.cfg.fake), started)
    log.info("eval.scenario", scenario=s.id, status=result.status, reason=result.reason[:200])
    return result


async def run_meeting_scenario(s: Scenario, ctx: RunContext, llm: Any) -> ScenarioResult:
    """A `channel: meeting` scenario: the worker's meeting mode on the fake transport (no browser)."""
    assert s.meeting is not None
    started = time.monotonic_ns()
    classifier = mt.classifier_for(llm, ctx.cfg.fast_model, s.meeting.persona.name)
    run = await mt.run_with_timeout(s.meeting, classifier, s.limits.max_minutes)
    expect = s.expect.meeting or mt.MeetingExpect()
    found = mt.score_meeting(
        s.meeting, expect, run, s.expect.spoken_must_match, s.expect.spoken_must_not_match
    )
    checks = [Check(c.name, c.category, c.ok, c.detail) for c in found]
    failed = [c for c in checks if not c.ok]
    handled = [r.handled_ms for r in run.rows if r.handled_ms is not None]
    result = ScenarioResult(
        id=s.id,
        set=s.set,
        status="fail" if failed else "pass",
        checks=tuple(checks),
        reason="; ".join(c.name + (f" ({c.detail})" if c.detail else "") for c in failed[:4]),
        turns=sum(1 for st in s.meeting.script if st.say is not None or st.chat is not None),
        latency_ms_p50=mt.handled_p50(run),
        latency_ms_max=round(max(handled)) if handled else None,
        duration_ms=(time.monotonic_ns() - started) // 1_000_000,
        transcript=tuple(
            {"who": r.who, "event": r.event, "expect": r.expect, "got": r.got, "handled_ms": r.handled_ms}
            for r in run.rows
        ),
    )
    log.info("eval.scenario", scenario=s.id, status=result.status, reason=result.reason[:200])
    return result


async def run_all(scenarios: Sequence[Scenario], ctx: RunContext, parallel: int = 1) -> list[ScenarioResult]:
    results: dict[str, ScenarioResult] = {}
    runnable: list[Scenario] = []
    meetings: list[Scenario] = []
    for s in scenarios:
        reason = skip_reason(s)
        if reason is not None:
            results[s.id] = ScenarioResult(id=s.id, set=s.set, status="skip", reason=reason)
        elif s.is_meeting:
            meetings.append(s)
        else:
            runnable.append(s)
    if meetings:
        meeting_llm = None if ctx.cfg.fake else build_live_llm(ctx.cfg)
        for s in meetings:  # sequential: real-time scenarios measure command latency
            results[s.id] = await run_meeting_scenario(s, ctx, meeting_llm)
    if runnable:
        llm = None if ctx.cfg.fake else build_live_llm(ctx.cfg)
        buyer_model = None if llm is None else buyer_text_model(ctx.cfg, llm)
        async with AsyncExitStack() as stack:
            slots = max(1, min(parallel, len(runnable)))
            pool: asyncio.Queue[FixtureApp] = asyncio.Queue()
            for _ in range(slots):
                pool.put_nowait(await stack.enter_async_context(fixture.launch()))

            async def one(s: Scenario) -> None:
                app = await pool.get()
                try:
                    results[s.id] = await run_scenario(s, app, ctx, llm, buyer_model)
                finally:
                    pool.put_nowait(app)

            await asyncio.gather(*(one(s) for s in runnable))
    return [results[s.id] for s in scenarios]
