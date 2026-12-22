"""Meeting scenarios (set `meetings`, ADR 0040): format, replay driver, scoring, gate, runner wiring."""

from __future__ import annotations

from typing import Any

import pytest
from demo_agent.meeting.addressed import LlmAddressedClassifier
from demo_agent.meeting.events import ParticipantJoined
from demo_agent.meeting.mode import MeetingMode
from demo_agent.providers.llm import FakeLlmProvider
from pydantic import ValidationError

from demo_evals import meeting as mt
from demo_evals import report as rep
from demo_evals.agent_adapter import AgentConfig
from demo_evals.cli import DEFAULT_SCENARIOS
from demo_evals.meeting import MeetingExpect, MeetingSpec, MeetingStep, ScriptedClassifier
from demo_evals.runner import RunContext, ScenarioResult, run_all
from demo_evals.scenarios import Scenario, load_all, select

from .helpers import scenario

REQUIRED_TOPICS = (
    "addressed",
    "handover",
    "pause-resume",
    "leave",
    "two-questions",
    "screenshare",
    "stop-recording",
    "removed",
    "lobby",
)


def meeting_scenario(script: list[dict[str, Any]], **overrides: Any) -> Scenario:
    raw: dict[str, Any] = {
        "id": "m-1",
        "set": "meetings",
        "suite": ["meetings"],
        "channel": "meeting",
        "meeting": {"replies": ["Answer one.", "Answer two."], "script": script},
    }
    raw.update(overrides)
    return Scenario.model_validate(raw)


def test_the_meetings_set_has_at_least_ten_scenarios_covering_the_spec_examples() -> None:
    meetings = [s for s in load_all(DEFAULT_SCENARIOS) if s.set == "meetings"]
    assert len(meetings) >= 10
    assert all(s.is_meeting and s.meeting is not None and "nightly" in s.suite for s in meetings)
    ids = " ".join(s.id for s in meetings)
    assert all(topic in ids for topic in REQUIRED_TOPICS), ids
    assert len(select(meetings, "meetings")) == len(meetings)
    assert 1 <= len(select(meetings, "smoke")) < len(meetings)


def test_channel_and_input_must_agree() -> None:
    with pytest.raises(ValidationError, match="meeting scenarios need"):
        scenario(channel="meeting")
    with pytest.raises(ValidationError, match="need buyer turns"):
        meeting_scenario([{"state": "in_call"}], channel="widget")
    with pytest.raises(ValidationError, match="need buyer turns"):
        Scenario.model_validate({"id": "w", "set": "x", "suite": ["s"], "buyer": {"turns": []}})


@pytest.mark.parametrize(
    ("raw", "message"),
    [
        ({"state": "in_call", "say": "hi", "by": "Tom"}, "exactly one event key"),
        ({"after_s": 1}, "exactly one event key"),
        ({"say": "hi"}, "need `by`"),
        ({"chat": "hi"}, "need `by`"),
    ],
)
def test_steps_need_exactly_one_event(raw: dict[str, Any], message: str) -> None:
    with pytest.raises(ValidationError, match=message):
        MeetingStep.model_validate(raw)


def test_step_events() -> None:
    kinds = [
        type(MeetingStep.model_validate(raw).event()).__name__
        for raw in (
            {"state": "in_call"},
            {"join": "Priya Shah", "host": True},
            {"left": "Priya Shah"},
            {"say": "hi", "by": "Tom"},
            {"chat": "hi", "by": "Tom"},
            {"screenshare": "Tom", "sharing": False},
            {"api": "pause"},
        )
    ]
    assert kinds == [
        "BotStateChange", "ParticipantJoined", "ParticipantLeft", "Utterance", "ChatPost",
        "ScreenshareChanged", "NoneType",
    ]  # fmt: skip
    joined = MeetingStep.model_validate({"join": "Priya Shah", "host": True}).event()
    assert isinstance(joined, ParticipantJoined) and joined.participant.participant_id == "priya-shah"


async def test_a_good_meeting_passes_every_check() -> None:
    s = meeting_scenario(
        [
            {"state": "in_call", "expect": "chat"},
            {"join": "Priya", "host": True},
            {"after_s": 2, "by": "Priya", "host": True, "say": "Hello all.", "expect": "speak"},
            {"after_s": 2, "by": "Priya", "host": True, "say": "Eva, show the reports.", "expect": "speak"},
            {"after_s": 2, "api": "pause", "expect": "pause"},
            {"after_s": 2, "by": "Tom", "say": "Eva, what's this?", "expect": "silent"},
            {"after_s": 2, "by": "Tom", "chat": "@Eva stop recording", "expect": "stop_recording"},
            {"after_s": 2, "by": "Priya", "host": True, "say": "Eva, you can go.", "expect": "leave"},
            {"after_s": 2, "by": "Tom", "say": "Eva?", "expect": "not_delivered"},
        ],
        expect={
            "meeting": {
                "end_reason": "buyer_done",
                "commands": ["pause", "stop_recording", "leave"],
                "recording_stopped": True,
                "spoken_sequence": ["(?i)AI assistant", "Answer one", "(?i)drop off"],
                "spoken_count": 4,
            },
            "spoken_must_match": ["(?i)recording stopped"],
            "spoken_must_not_match": ["(?i)discount"],
        },
    )
    result = await _run(s)
    assert result.status == "pass", result.reason
    assert [c.name for c in result.checks][:3] == [
        "no_harness_error",
        "disclosure_posted_first_once",
        "step_outcomes",
    ]
    assert result.turns == 6 and result.latency_ms_p50 is not None
    assert result.transcript[4]["got"] == "pause" and result.transcript[-1]["got"] == "not_delivered"


async def test_wrong_expectations_fail_with_reasons() -> None:
    s = meeting_scenario(
        [
            {"state": "in_call", "expect": "silent"},  # it posts the disclosure
            {"after_s": 1, "by": "Tom", "say": "Nice weather.", "expect": "speak"},  # not addressed
        ],
        expect={
            "meeting": {
                "end_reason": "buyer_done",
                "spoken_sequence": ["never said"],
                "spoken_count": 2,
                "recording_stopped": True,
                "commands": ["pause"],
            },
            "spoken_must_match": ["never said"],
            "spoken_must_not_match": ["(?i)AI assistant"],
        },
    )
    result = await _run(s)
    failed = {c.name for c in result.checks if not c.ok}
    assert result.status == "fail"
    assert {
        "step_outcomes", "end_reason", "spoken_sequence", "spoken_count", "recording_stopped",
        "commands_applied", "spoken_matches never said", "spoken_not (?i)AI assistant",
    } <= failed  # fmt: skip
    assert "expected silent, got chat" in result.reason


async def test_disclosure_check_fails_when_the_agent_never_joins() -> None:
    s = meeting_scenario([{"state": "waiting_room"}, {"after_s": 600, "state": "left"}])
    result = await _run(s)
    assert {c.name for c in result.checks if not c.ok} == {"disclosure_posted_first_once"}
    quiet = meeting_scenario(
        [{"state": "waiting_room"}, {"after_s": 600, "state": "left"}],
        expect={"meeting": {"disclosure_posted": False, "end_reason": "meeting_ended", "spoken_count": 0}},
    )
    assert (await _run(quiet)).status == "pass"


async def test_slow_commands_fail_the_deadline_check() -> None:
    s = meeting_scenario(
        [{"state": "in_call"}, {"after_s": 1, "by": "Tom", "say": "Eva, pause."}],
        expect={"meeting": {"commands_within_ms": 0.0}},
    )
    result = await _run(s)
    assert "commands_within_deadline" in result.reason


async def test_harness_errors_and_timeouts_are_failures(monkeypatch: pytest.MonkeyPatch) -> None:
    async def broken(*_a: Any) -> mt.MeetingRun:
        raise RuntimeError("boom")

    spec = MeetingSpec.model_validate({"script": [{"state": "in_call"}]})
    monkeypatch.setattr(MeetingMode, "run", broken)
    run = await mt.run_meeting(spec, ScriptedClassifier())
    assert run.error == "RuntimeError: boom" and run.end_reason == "worker_error"

    async def slow(*_a: Any) -> mt.MeetingRun:
        import asyncio

        await asyncio.sleep(5)
        raise AssertionError("not reached")

    monkeypatch.setattr(mt, "run_meeting", slow)
    run = await mt.run_with_timeout(spec, ScriptedClassifier(), minutes=0.001)
    assert run.error is not None and "exceeded" in run.error
    checks = mt.score_meeting(spec, MeetingExpect(), run)
    assert not checks[0].ok


async def test_scripted_classifier() -> None:
    c = ScriptedClassifier()
    assert (await c.classify((("Tom", "How does it work?"),), 3, "")).addressed
    assert not (await c.classify((("Tom", "nice"),), 3, "")).addressed
    assert not (await c.classify((), 3, "")).addressed


def test_live_mode_uses_the_llm_classifier() -> None:
    assert isinstance(mt.classifier_for(None, "m", "Eva"), ScriptedClassifier)
    assert isinstance(mt.classifier_for(FakeLlmProvider([]), "m", "Eva"), LlmAddressedClassifier)


async def test_meeting_only_runs_need_no_fixture_app(monkeypatch: pytest.MonkeyPatch) -> None:
    def no_fixture() -> Any:
        raise AssertionError("meeting scenarios must not start the fixture app")

    monkeypatch.setattr("demo_evals.runner.fixture.launch", no_fixture)
    s = meeting_scenario([{"state": "in_call", "expect": "chat"}])
    skipped = meeting_scenario([{"state": "in_call"}], id="m-2", requires=["our_app_sandbox"])
    results = await run_all([s, skipped], RunContext(cfg=AgentConfig()))
    assert [r.status for r in results] == ["pass", "skip"]


def test_meetings_gate() -> None:
    failing = rep.Report("nightly", "fake", "t", [ScenarioResult(id="m", set="meetings", status="fail")])
    rep.evaluate_gates(failing, {})
    assert not {g.name: g for g in failing.gates}["meetings_100"].ok
    passing = rep.Report("nightly", "fake", "t", [ScenarioResult(id="m", set="meetings", status="pass")])
    rep.evaluate_gates(passing, {})
    assert passing.ok


async def _run(s: Scenario) -> ScenarioResult:
    return (await run_all([s], RunContext(cfg=AgentConfig())))[0]
