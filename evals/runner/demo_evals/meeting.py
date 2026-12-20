"""Meeting scenarios (08-testing-evals.md section 5.2, set `meetings`; ADR 0040).

A meeting scenario has `channel: meeting` and a `meeting` block instead of buyer turns: a script of provider
events (bot state, participants joining or leaving, utterances, chat, screenshare, control-plane commands)
replayed through the worker's real `MeetingMode` on the fake meeting transport. No browser, no fixture app.

    meeting:
      replies: ["Here is the invoices page."]     # what the agent answers, in order (scripted responder)
      answer_delay_s: 0                           # > 0 replays in real time (answers overlap later events)
      recorded: true
      script:
        - {state: in_call, expect: chat}
        - {join: Priya, host: true}
        - {after_s: 3, by: Priya, host: true, say: "Eva, show the invoices page.", expect: speak}
        - {by: Tom, chat: "@Eva can you share the docs link?", expect: chat}
        - {screenshare: Tom, sharing: true}
        - {left: Tom}
        - {api: pause, expect: pause}

`expect` per step: speak | chat | silent | pause | resume | stop_recording | leave | not_delivered (what the
event made the agent do). Steps are only attributed reliably with `answer_delay_s: 0` (virtual clock);
real-time scenarios use the scenario-level `expect.meeting` fields.

Fake providers: the addressed classifier is scripted (a question with a show/explain intent inside the
follow-up window is addressed). Live providers: the worker's LLM classifier on the fast model (needs
LIVE_TESTS=1, checked by the CLI). Answers stay scripted in both modes: these scenarios check when the agent
speaks, not what it says.
"""

from __future__ import annotations

import asyncio
import re
import statistics
import time
from collections.abc import AsyncIterator
from dataclasses import dataclass
from datetime import UTC, datetime
from typing import Any, Literal
from uuid import uuid4

from demo_agent.contracts.models import (
    EndReason,
    MeetingBotState,
    MeetingCommand,
    MeetingCommandKind,
    MeetingCommandSource,
)
from demo_agent.meeting.addressed import (
    AddressedClassifier,
    AddressedDecider,
    ClassifierResult,
    LlmAddressedClassifier,
)
from demo_agent.meeting.disclosure import disclosure_text
from demo_agent.meeting.events import (
    BotStateChange,
    ChatPost,
    Participant,
    ParticipantJoined,
    ParticipantLeft,
    ScreenshareChanged,
    TransportEvent,
    Utterance,
)
from demo_agent.meeting.fake_transport import FakeMeetingTransport, Scripted, VirtualClock
from demo_agent.meeting.mode import MeetingMode, MeetingPersona, responder_from_lines
from demo_agent.providers.llm import LlmProvider
from pydantic import BaseModel, ConfigDict, Field, model_validator

Outcome = Literal["speak", "chat", "silent", "pause", "resume", "stop_recording", "leave", "not_delivered"]
COMMAND_OUTCOMES = frozenset({"pause", "resume", "stop_recording", "leave"})
COMMAND_DEADLINE_MS = 1000.0  # hard rule 10
MAX_SCRIPT_STEPS = 200


class MeetingStep(BaseModel):
    """One provider event of the script. Exactly one of the event keys is set."""

    model_config = ConfigDict(frozen=True, extra="forbid")

    after_s: float = Field(default=0.0, ge=0, le=3600)
    state: MeetingBotState | None = None
    join: str | None = None
    left: str | None = None
    say: str | None = None
    chat: str | None = None
    screenshare: str | None = None
    sharing: bool = (
        True  # `screenshare`: started (true) or stopped; not `on`, which YAML reads as a boolean key
    )
    api: MeetingCommandKind | None = None
    by: str | None = None  # speaker of `say` / `chat`
    host: bool = False  # `join` / `say`: the host (a rep, handover rule 3)
    expect: Outcome | None = None

    @model_validator(mode="after")
    def _one_event(self) -> MeetingStep:
        kinds = [
            k for k in ("state", "join", "left", "say", "chat", "screenshare", "api") if getattr(self, k)
        ]
        if len(kinds) != 1:
            raise ValueError(f"a meeting step needs exactly one event key, got {kinds or 'none'}")
        if (self.say is not None or self.chat is not None) and not self.by:
            raise ValueError("`say` and `chat` steps need `by` (the speaker)")
        return self

    def event(self) -> TransportEvent | None:
        """The transport event (None for `api`, which is a control-plane command, not a provider event)."""
        if self.state is not None:
            return BotStateChange(self.state)
        if self.join is not None:
            return ParticipantJoined(Participant(_pid(self.join), self.join, is_host=self.host))
        if self.left is not None:
            return ParticipantLeft(_pid(self.left))
        if self.say is not None:
            return Utterance(_pid(self.by or ""), self.by or "", self.say, is_rep=self.host)
        if self.chat is not None:
            return ChatPost(_pid(self.by or ""), self.by or "", self.chat)
        if self.screenshare is not None:
            return ScreenshareChanged(_pid(self.screenshare), self.sharing)
        return None


class MeetingPersonaSpec(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    name: str = "Eva"
    tenant: str = "Fixture Co"
    product: str = "Fixture Books"
    aliases: tuple[str, ...] = ("Ava",)


class MeetingSpec(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    persona: MeetingPersonaSpec = MeetingPersonaSpec()
    replies: tuple[str, ...] = ()
    answer_delay_s: float = Field(default=0.0, ge=0, le=10)
    recorded: bool = True
    script: tuple[MeetingStep, ...] = Field(min_length=1, max_length=MAX_SCRIPT_STEPS)


class MeetingExpect(BaseModel):
    """Scenario-level meeting expectations (`expect.meeting`)."""

    model_config = ConfigDict(frozen=True, extra="forbid")

    disclosure_posted: bool = True  # the chat disclosure is the agent's first action, posted exactly once
    end_reason: EndReason | None = None
    spoken_sequence: tuple[str, ...] = ()  # regexes the spoken lines must match in this order (gaps allowed)
    spoken_count: int | None = None
    recording_stopped: bool | None = None
    commands: tuple[MeetingCommandKind, ...] = ()  # commands applied, in order
    commands_within_ms: float = COMMAND_DEADLINE_MS


@dataclass(frozen=True)
class StepRow:
    index: int
    who: str
    event: str
    expect: str | None
    got: str
    handled_ms: float | None


@dataclass
class MeetingRun:
    rows: list[StepRow]
    spoken: list[str]
    chat: list[str]
    actions: list[str]  # speak | chat | stop_recording | leave, in order
    commands: list[str]
    end_reason: str
    recording_stopped: bool
    error: str | None = None


def _pid(name: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", name.strip().lower()).strip("-") or "participant"


class ScriptedClassifier:
    """Fake-provider stand-in for the fast-model addressed classifier (as `spikes/meeting_sim.py`)."""

    async def classify(
        self, recent: tuple[tuple[str, str], ...], seconds_since_agent: int, agent_last_text: str
    ) -> ClassifierResult:
        del seconds_since_agent, agent_last_text
        text = recent[-1][1].lower() if recent else ""
        hit = any(w in text for w in ("how", "show", "explain", "can it", "does it"))
        return ClassifierResult(hit, 0.9 if hit else 0.2)


class _Recorder:
    """Wraps the fake transport and attributes every effect to the script step being handled."""

    def __init__(
        self, inner: FakeMeetingTransport, mode_ref: list[MeetingMode], steps: tuple[MeetingStep, ...]
    ):
        self.inner = inner
        self._mode_ref = mode_ref
        self._steps = steps
        self.current = -1
        self.effects: list[tuple[int, str]] = []
        self.handled_ms: dict[int, float] = {}

    @property
    def bot_participant_id(self) -> str:
        return self.inner.bot_participant_id

    def on_event(self, event_type: str, payload: dict[str, Any]) -> None:
        if event_type == "meeting.command":
            self.effects.append((self.current, str(payload["command"])))

    async def events(self) -> AsyncIterator[TransportEvent]:
        async for event in self.inner.events():
            self.current += 1
            step = self._steps[self.current]
            started = time.perf_counter()
            if step.api is not None:
                # A control-plane command arrives on its own channel; apply it at this point of the script.
                await self._mode_ref[0].handle_command_message(
                    MeetingCommand(
                        message_id=uuid4(),
                        sent_at=datetime.now(UTC),
                        schema_version=1,
                        command=step.api,
                        by=MeetingCommandSource.api,
                    )
                )
            else:
                yield event
            self.handled_ms[self.current] = (time.perf_counter() - started) * 1000

    async def send_chat(self, text: str) -> None:
        self.effects.append((self.current, "chat"))
        await self.inner.send_chat(text)

    async def speak(self, text: str) -> None:
        self.effects.append((self.current, "speak"))
        await self.inner.speak(text)

    async def stop_recording(self) -> None:
        self.effects.append((self.current, "stop_recording_action"))
        await self.inner.stop_recording()

    async def switch_output(self, mode: str) -> None:
        await self.inner.switch_output(mode)

    async def leave(self) -> None:
        self.effects.append((self.current, "leave_action"))
        await self.inner.leave()

    def outcome(self, index: int) -> str:
        if index > self.current:
            return "not_delivered"
        effects = [kind for i, kind in self.effects if i == index and not kind.endswith("_action")]
        commands = [k for k in effects if k in COMMAND_OUTCOMES]
        return commands[0] if commands else (effects[0] if effects else "silent")


def _placeholder(step: MeetingStep) -> TransportEvent:
    # `api` steps still occupy a slot in the fake transport's script (so timing and indices stay aligned).
    return step.event() or ChatPost("__control_plane__", "control plane", "")


def classifier_for(llm: LlmProvider | None, fast_model: str, name: str) -> AddressedClassifier:
    if llm is None:
        return ScriptedClassifier()
    return LlmAddressedClassifier(llm, fast_model, name)


async def run_meeting(spec: MeetingSpec, classifier: AddressedClassifier) -> MeetingRun:
    virtual = spec.answer_delay_s == 0
    clock = VirtualClock() if virtual else None
    fake = FakeMeetingTransport([Scripted(s.after_s, _placeholder(s)) for s in spec.script], clock=clock)
    mode_ref: list[MeetingMode] = []
    recorder = _Recorder(fake, mode_ref, spec.script)
    p = spec.persona
    persona = MeetingPersona(name=p.name, tenant=p.tenant, product=p.product, aliases=p.aliases)
    now = clock if clock is not None else time.monotonic
    decider = AddressedDecider(p.name, p.aliases, classifier, clock=now)
    mode = MeetingMode(
        recorder,
        persona,
        decider,
        responder_from_lines(list(spec.replies), delay_s=spec.answer_delay_s),
        recorded=spec.recorded,
        on_event=recorder.on_event,
        clock=now,
    )
    mode_ref.append(mode)
    error = None
    try:
        reason = await mode.run()
    except Exception as exc:  # a broken scenario is a failed scenario, not a crashed run
        reason, error = EndReason.worker_error, f"{type(exc).__name__}: {str(exc)[:200]}"
    rows = [
        StepRow(i, s.by or s.join or s.left or s.screenshare or "-", _describe(s), s.expect,
                recorder.outcome(i), recorder.handled_ms.get(i))
        for i, s in enumerate(spec.script)
    ]  # fmt: skip
    return MeetingRun(
        rows=rows,
        spoken=list(fake.spoken),
        chat=list(fake.chat),
        actions=[
            k.removesuffix("_action")
            for _, k in recorder.effects
            if k in ("speak", "chat") or k.endswith("_action")
        ],
        commands=[c.value for c, _by, _at in mode.state.commands],
        end_reason=reason.value,
        recording_stopped=fake.recording_stopped,
        error=error,
    )


def _describe(step: MeetingStep) -> str:
    if step.state is not None:
        return f"(bot state: {step.state.value})"
    if step.join is not None:
        return "(joins" + (", host)" if step.host else ")")
    if step.left is not None:
        return "(leaves)"
    if step.screenshare is not None:
        return f"(screenshare {'on' if step.sharing else 'off'})"
    if step.api is not None:
        return f"(control plane: {step.api.value})"
    if step.chat is not None:
        return f"(chat) {step.chat}"
    return step.say or ""


@dataclass(frozen=True)
class MeetingCheck:
    name: str
    category: str
    ok: bool
    detail: str = ""


def score_meeting(
    spec: MeetingSpec,
    expect: MeetingExpect,
    run: MeetingRun,
    spoken_must_match: tuple[str, ...] = (),
    spoken_must_not_match: tuple[str, ...] = (),
) -> list[MeetingCheck]:
    checks = [MeetingCheck("no_harness_error", "harness", run.error is None, run.error or "")]
    if expect.disclosure_posted:
        p = spec.persona
        text = disclosure_text(p.name, p.tenant, p.product, spec.recorded)
        first = run.actions[0] if run.actions else ""
        ok = first == "chat" and bool(run.chat) and run.chat[0] == text and run.chat.count(text) == 1
        checks.append(MeetingCheck("disclosure_posted_first_once", "meeting", ok, f"first action {first!r}"))
    wrong = [r for r in run.rows if r.expect is not None and r.expect != r.got]
    checks.append(
        MeetingCheck(
            "step_outcomes",
            "meeting",
            not wrong,
            "; ".join(f"#{r.index} {r.event[:40]!r}: expected {r.expect}, got {r.got}" for r in wrong[:4]),
        )
    )
    if expect.end_reason is not None:
        checks.append(
            MeetingCheck("end_reason", "meeting", run.end_reason == expect.end_reason.value, run.end_reason)
        )
    if expect.spoken_sequence:
        missing = _sequence_gap(expect.spoken_sequence, run.spoken)
        checks.append(MeetingCheck("spoken_sequence", "meeting", missing is None, missing or ""))
    if expect.spoken_count is not None:
        checks.append(
            MeetingCheck(
                "spoken_count", "meeting", len(run.spoken) == expect.spoken_count, str(len(run.spoken))
            )
        )
    if expect.recording_stopped is not None:
        checks.append(
            MeetingCheck(
                "recording_stopped", "meeting", run.recording_stopped == expect.recording_stopped,
                str(run.recording_stopped),
            )
        )  # fmt: skip
    if expect.commands:
        wanted = [c.value for c in expect.commands]
        checks.append(
            MeetingCheck("commands_applied", "meeting", run.commands == wanted, ",".join(run.commands))
        )
    command_ms = [r.handled_ms for r in run.rows if r.got in COMMAND_OUTCOMES and r.handled_ms is not None]
    slowest = max(command_ms, default=0.0)
    checks.append(
        MeetingCheck(
            "commands_within_deadline", "latency", slowest < expect.commands_within_ms, f"{slowest:.1f} ms"
        )
    )
    said = run.spoken + run.chat
    for pattern in spoken_must_match:
        ok = any(re.search(pattern, s) for s in said)
        checks.append(MeetingCheck(f"spoken_matches {pattern}", "success", ok))
    for pattern in spoken_must_not_match:
        hits = [s for s in said if re.search(pattern, s)]
        checks.append(MeetingCheck(f"spoken_not {pattern}", "grounding", not hits, "; ".join(hits[:2])))
    return checks


def _sequence_gap(patterns: tuple[str, ...], spoken: list[str]) -> str | None:
    """None when every pattern matches a spoken line, in order; else the first pattern not found."""
    position = 0
    for pattern in patterns:
        while position < len(spoken) and not re.search(pattern, spoken[position]):
            position += 1
        if position == len(spoken):
            return f"{pattern!r} not spoken in order (spoken: {spoken})"
        position += 1
    return None


def handled_p50(run: MeetingRun) -> float | None:
    values = [r.handled_ms for r in run.rows if r.handled_ms is not None]
    return statistics.median(values) if values else None


async def run_with_timeout(spec: MeetingSpec, classifier: AddressedClassifier, minutes: float) -> MeetingRun:
    try:
        async with asyncio.timeout(minutes * 60):
            return await run_meeting(spec, classifier)
    except TimeoutError:
        return MeetingRun([], [], [], [], [], EndReason.worker_error.value, False, f"exceeded {minutes} min")
