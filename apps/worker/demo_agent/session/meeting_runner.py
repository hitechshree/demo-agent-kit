"""Meeting sessions (channel `meeting`; 04-worker.md section 12; ADRs 0032, 0038): the media runner.

`MeetingRunner` wraps the LiveKit runner of the stage room (product screen, the agent's voice, the `stage`
data topic; the provider bot streams the stage page into the call) and runs `MeetingMode` over the provider
transport.
The lifecycle sees an ordinary `MediaRunner` + `AgentHost`:

- `join`: the inner runner joins the room and publishes the product screen.
- `start_agent`: the live agent starts with the meeting tools (`ToolContext.meeting` is meeting mode;
  `present_slides` is served by task 2.4's `SlidePresenter` over the same room); then meeting mode starts, the
  control-plane commands (`meeting.command.<session_id>`) are subscribed and the persona's opening slides run.
  Addressed questions become voice turns of the conversation (`Conversation.answer`); the conversation does
  not take turns from room audio in meetings.
- `say` (idle prompt, closing line): through meeting mode, so silent while paused or after leaving.
- `leave`: meeting mode leaves the call if it has not, then the room.
When meeting mode ends (leave command, removed, caps), `signals.request_end(reason)` ends the session.
"""

from __future__ import annotations

import asyncio
import contextlib
import dataclasses
import math
import time
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass
from typing import Any, Protocol
from uuid import UUID

import structlog

from demo_agent import contracts as c
from demo_agent.agent.lines import lines_for
from demo_agent.agent.speech_filter import SpeechFilter
from demo_agent.contracts.models import (
    AssignSession,
    EndReason,
    EventActor,
    MeetingAssignment,
    MeetingCommand,
)
from demo_agent.meeting.addressed import AddressedClassifier, AddressedDecider
from demo_agent.meeting.chat import chat_guard
from demo_agent.meeting.mode import MeetingLimits, MeetingMode, MeetingPersona, MeetingServices
from demo_agent.meeting.participants import ParticipantSink, ParticipantSync, ParticipantTracker
from demo_agent.meeting.slides import present_opening_slides
from demo_agent.meeting.stage import TopicStagePublisher
from demo_agent.meeting.transport_ws import MeetingTransport, Speaker
from demo_agent.session.agent_events import SessionEventSink
from demo_agent.session.context import SessionContext
from demo_agent.session.costs import UsageMeter
from demo_agent.session.live import SessionSignals
from demo_agent.session.live_agent import AgentSetup, LiveAgent
from demo_agent.session.recovery import IdleTracker
from demo_agent.tools.base import ToolHandler
from demo_agent.tools.present_slides import PresentSlides, SlidePresenter

log = structlog.get_logger(__name__)

LEAVE_WAIT_S = 3.0
READY_POLL_S = 0.25
MAX_QUESTION_CHARS = 1000

CommandHandler = Callable[[MeetingCommand], Awaitable[None]]
Unsubscribe = Callable[[], Awaitable[None]]
SubscribeCommands = Callable[[UUID, CommandHandler], Awaitable[Unsubscribe]]
TransportFactory = Callable[[Speaker], MeetingTransport]


class RoomRunner(Protocol):
    """The stage room runner (`LiveKitRunner`)."""

    signals: SessionSignals
    idle: IdleTracker
    agent: LiveAgent | None

    async def join(self, page: Any) -> None: ...

    async def start_agent(self, setup: AgentSetup) -> None: ...

    async def say(self, text: str) -> None: ...

    async def publish(self, topic: str, payload: bytes) -> None: ...

    async def leave(self) -> None: ...


@dataclass(frozen=True)
class MeetingParts:
    """Per-session collaborators built by main.py (real) or tests (fakes)."""

    transport: TransportFactory
    presenter: Callable[[RoomRunner], SlidePresenter] | None = None
    participants: ParticipantSink | None = None
    classifier: AddressedClassifier | None = None
    subscribe_commands: SubscribeCommands | None = None
    limits: MeetingLimits = dataclasses.field(default_factory=MeetingLimits)


def meeting_persona(meeting: MeetingAssignment, context: SessionContext) -> MeetingPersona:
    """The persona as meeting mode needs it; the bot's display name wins over the persona name."""
    return MeetingPersona(
        name=(meeting.bot_name or context.persona.name).strip()[:100] or context.persona.name,
        tenant=context.tenant.name,
        product=context.app.name,
        language=context.persona.default_language,
        disclosure_texts=dict(context.persona.disclosure_text),
    )


def narration_turn(result: c.ToolResult) -> str:
    """The turn narrating one opening slide; the slide text stays inside `<untrusted_doc>` (hard rule 5)."""
    data = result.data if isinstance(result.data, Mapping) else {}
    source = str(data.get("narration_source") or "")
    return (
        "Opening slides: present the slide now on screen to the meeting in two or three sentences, "
        f"then stop and do not call present_slides. {result.message}\n{source}"
    )


class MeetingRunner:
    """`MediaRunner` + `AgentHost` for a meeting session (see the module docstring)."""

    def __init__(
        self,
        inner: RoomRunner,
        assignment: AssignSession,
        context: SessionContext,
        parts: MeetingParts,
    ) -> None:
        if assignment.meeting is None:
            raise ValueError("a meeting session needs AssignSession.meeting")
        self._inner = inner
        self._assignment = assignment
        self._context = context
        self._parts = parts
        self._meeting = assignment.meeting
        self._mode: MeetingMode | None = None
        self._tasks: list[asyncio.Task[None]] = []
        self._unsubscribe: Unsubscribe | None = None
        self.presenter: SlidePresenter | None = None
        self.signals: SessionSignals = inner.signals
        # Meeting caps live in meeting mode (60 min, leave when alone); silence in a meeting is not idleness.
        self.idle = IdleTracker(math.inf, math.inf)

    @property
    def mode(self) -> MeetingMode | None:
        return self._mode

    async def join(self, page: Any) -> None:
        await self._inner.join(page)

    async def start_agent(self, setup: AgentSetup) -> None:
        mode = self._build_mode(setup)
        self._mode = mode
        extra: dict[str, ToolHandler] = {}
        if self._parts.presenter is not None:
            self.presenter = self._parts.presenter(self._inner)
            extra["present_slides"] = PresentSlides(self.presenter)  # type: ignore[assignment]
        await self._inner.start_agent(dataclasses.replace(setup, meeting=mode, extra_tools=extra))
        if self._parts.subscribe_commands is not None:
            self._unsubscribe = await self._parts.subscribe_commands(
                self._assignment.session_id, mode.handle_command_message
            )
        self._tasks.append(asyncio.create_task(self._run(mode, setup.usage), name="meeting-mode"))
        if self.presenter is not None and self._context.persona.meeting_slides is not None:
            opening = self._opening(mode, self.presenter)
            self._tasks.append(asyncio.create_task(opening, name="opening-slides"))

    def _build_mode(self, setup: AgentSetup) -> MeetingMode:
        transport = self._parts.transport(self._inner.say)
        persona = meeting_persona(self._meeting, self._context)
        sink = SessionEventSink(setup.record)

        def on_event(event_type: str, payload: dict[str, Any]) -> None:
            actor = EventActor.participant if event_type == "utterance.final" else None
            sink.emit(event_type, payload, actor=actor)

        tracker = ParticipantTracker(transport.bot_participant_id)
        sync = ParticipantSync(tracker, self._parts.participants) if self._parts.participants else None
        will_confirm = lines_for(persona.language).will_confirm
        return MeetingMode(
            transport,
            persona,
            AddressedDecider(persona.name, persona.aliases, self._parts.classifier, on_event=on_event),
            self._respond,
            recorded=self._context.tenant.recording_enabled,
            on_event=on_event,
            limits=self._parts.limits,
            services=MeetingServices(
                tracker=tracker,
                sync=sync,
                stage=TopicStagePublisher(self._inner),
                chat_guard=chat_guard(self._speech_filter, will_confirm),
            ),
        )

    def _speech_filter(self) -> SpeechFilter | None:
        agent = self._inner.agent
        return agent.brain.speech_filter if agent is not None else None

    async def _respond(self, speaker: str, question: str) -> str:
        """An addressed question as a voice turn; the reply is spoken by the conversation, not returned."""
        agent = self._inner.agent
        if agent is None:
            return ""
        prefix = f"{speaker}: " if speaker else ""
        await agent.conversation.answer(prefix + question[:MAX_QUESTION_CHARS])
        return ""

    async def _run(self, mode: MeetingMode, usage: UsageMeter) -> None:
        try:
            reason = await mode.run()
        except Exception as exc:  # meeting mode never raises by design; a bug still ends the session
            log.exception("meeting.mode_crashed", reason=type(exc).__name__)
            reason = EndReason.worker_error
        joined = mode.state.joined_at
        if joined is not None:  # meeting-bot minutes for cost accounting (04-worker.md section 13)
            usage.meeting_minutes = max(0.0, (time.monotonic() - joined) / 60)
        log.info("meeting.ended", session_id=str(self._assignment.session_id), end_reason=reason.value)
        self.signals.request_end(reason)

    async def _opening(self, mode: MeetingMode, presenter: SlidePresenter) -> None:
        """Persona option "start meetings with slides N..M" once the disclosure has been spoken (ADR 0032)."""
        while not mode.state.disclosure_spoken:
            if mode.state.left:
                return
            await asyncio.sleep(READY_POLL_S)

        async def narrate(result: c.ToolResult) -> None:
            await mode.speak_turn(lambda: self._respond("", narration_turn(result)))

        try:
            shown = await present_opening_slides(
                presenter, self._context.persona.meeting_slides, narrate, lambda: mode.free_to_present
            )
            log.info("meeting.opening_slides", shown=shown)
        except Exception as exc:  # slides are optional; the demo goes on with the product
            log.warning("meeting.opening_slides_failed", reason=type(exc).__name__)

    async def say(self, text: str) -> None:
        if self._mode is None:
            await self._inner.say(text)
            return
        await self._mode.speak(text)

    async def leave(self) -> None:
        mode = self._mode
        if mode is not None and not mode.state.left:
            with contextlib.suppress(Exception):
                await asyncio.wait_for(mode.end(), LEAVE_WAIT_S)
        if self._unsubscribe is not None:
            with contextlib.suppress(Exception):
                await self._unsubscribe()
            self._unsubscribe = None
        for task in self._tasks:
            with contextlib.suppress(TimeoutError, asyncio.CancelledError, Exception):
                await asyncio.wait_for(asyncio.shield(task), LEAVE_WAIT_S)
            task.cancel()
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await task
        self._tasks.clear()
        await self._inner.leave()
