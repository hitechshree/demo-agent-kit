"""Meeting spike, offline part (task 0.8): replay a scripted meeting through meeting mode (fake transport).

`uv run python -m demo_agent.spikes.meeting_sim` (add `--llm qwen3:4b-instruct` to use the real addressed
classifier through Ollama instead of the scripted one).

No RECALL_API_KEY is configured, so no bot joins a real Zoom / Teams / Meet call (task 0.8: skip real calls
and build only fakes). This replay checks the decisions a real call depends on: when the agent speaks, when
it stays quiet, and that pause / resume / stop recording / leave are applied at once. Each row records how
long meeting mode took to handle the event (`handled_ms`); with a scripted responder that is the decision
cost only. Results go to docs/spikes/meetings/results-<stamp>.json.
"""

from __future__ import annotations

import argparse
import asyncio
import io
import json
import sys
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import asdict, dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Literal

from demo_agent.contracts.models import MeetingBotState
from demo_agent.meeting.addressed import (
    AddressedClassifier,
    AddressedDecider,
    ClassifierResult,
    LlmAddressedClassifier,
)
from demo_agent.meeting.mode import PAUSED_REPLY, MeetingMode, MeetingPersona, responder_from_lines
from demo_agent.meeting.transport_ws import (
    BotStateChange,
    ChatPost,
    FakeMeetingTransport,
    Scripted,
    TransportEvent,
    Utterance,
    VirtualClock,
)
from demo_agent.spikes.stats import percentile

REPO_ROOT = Path(__file__).resolve().parents[4]
RESULTS_DIR = REPO_ROOT / "docs" / "spikes" / "meetings"
PERSONA = MeetingPersona(name="Eva", tenant="Fixture Co", product="Fixture Books", aliases=("Ava",))
COMMAND_DEADLINE_MS = 1000.0

Outcome = Literal["speak", "chat", "silent", "pause", "resume", "stop_recording", "leave", "not_delivered"]


@dataclass(frozen=True)
class Step:
    after_s: float
    event: TransportEvent
    expect: Outcome
    why: str


def _say(who: str, text: str, rep: bool = False) -> Utterance:
    return Utterance(who.lower(), who, text, is_rep=rep)


SCRIPT: tuple[Step, ...] = (
    Step(0, BotStateChange(MeetingBotState.in_call), "chat", "joins: disclosure posted in chat"),
    Step(
        3, _say("Priya", "Thanks for joining everyone.", rep=True), "speak", "host's first words: disclosure"
    ),
    Step(3, _say("Tom", "Happy to be here."), "silent", "people talking to each other"),
    Step(
        3, _say("Priya", "Eva, can you show us the invoices page?", rep=True), "speak", "rule 1: name first"
    ),
    Step(6, _say("Tom", "How does it handle overdue invoices?"), "speak", "rule 2: follow-up question"),
    Step(2, _say("Aisha", "Tom, we had that problem last quarter."), "silent", "humans talking"),
    Step(2, _say("Tom", "Yes, what did we do then?"), "silent", "question, but two humans mid-exchange"),
    Step(30, _say("Aisha", "Ava, does it export to CSV?"), "speak", "rule 1 via STT spelling alias"),
    Step(
        5, _say("Tom", "So I was wondering, hey Ava, what about reports?"), "speak", "'hey <name>' later on"
    ),
    Step(4, _say("Aisha", "Aha, that's the era we're in."), "silent", "near-name words do not wake it"),
    Step(
        25,
        _say("Priya", "Eva, you can go to the reports page now.", rep=True),
        "speak",
        "a request, not leave",
    ),
    Step(25, _say("Priya", "Let's talk about Eva's rollout later.", rep=True), "silent", "about the agent"),
    Step(3, _say("Priya", "Eva, pause for a moment.", rep=True), "pause", "command"),
    Step(3, _say("Tom", "Eva, what's the pricing?"), "silent", "paused: only commands"),
    Step(3, _say("Priya", "Eva, you can continue.", rep=True), "resume", "command"),
    Step(3, _say("Aisha", "Eva, ek minute."), "pause", "Hindi command, Latin script (lines/hi.yaml)"),
    Step(3, _say("Priya", "Eva, आगे बढ़ो।", rep=True), "resume", "Hindi command, Devanagari"),
    Step(4, _say("Aisha", "Eva, stop recording please."), "stop_recording", "command, chat confirmation"),
    Step(30, _say("Tom", "The weather is nice today."), "silent", "small talk"),
    Step(3, ChatPost("tom", "Tom", "@Eva can you share the docs link?"), "chat", "rule 4: chat mention"),
    Step(
        4,
        _say("Priya", "Priya here, Eva please open the reports page.", rep=True),
        "speak",
        "rule 3: handover",
    ),
    Step(5, _say("Priya", "Thank you Eva, you can go.", rep=True), "leave", "command: closing line, leave"),
    Step(2, _say("Tom", "Eva, one more thing."), "not_delivered", "bot has left"),
)


class ScriptedClassifier:
    """Stand-in for the fast-model classifier: a question with a show/explain intent is addressed."""

    async def classify(
        self, recent: tuple[tuple[str, str], ...], seconds_since_agent: int, agent_last_text: str
    ) -> ClassifierResult:
        text = recent[-1][1].lower() if recent else ""
        hit = any(w in text for w in ("how", "show", "explain", "can it", "does it"))
        return ClassifierResult(hit, 0.9 if hit else 0.2)


@dataclass
class Row:
    index: int
    speaker: str
    text: str
    expect: str
    got: str
    ok: bool
    handled_ms: float | None
    why: str


class _Recorder:
    """Wraps the fake transport; attributes what the agent says, posts and does to the event that caused it.

    Answers run as tasks; with a virtual clock and an instant responder they finish before the next event is
    read, so everything happens while that event's index is current.
    """

    def __init__(self, inner: FakeMeetingTransport) -> None:
        self.inner = inner
        self.current = -1
        self.effects: list[tuple[int, str]] = []  # (step index, speak | chat | <command>)
        self.handled_ms: dict[int, float] = {}

    @property
    def bot_participant_id(self) -> str:
        return self.inner.bot_participant_id

    def on_event(self, event_type: str, payload: dict[str, object]) -> None:
        if event_type == "meeting.command":
            self.effects.append((self.current, str(payload["command"])))

    async def events(self) -> AsyncIterator[TransportEvent]:
        async for event in self.inner.events():
            self.current += 1
            started = time.perf_counter()
            yield event  # resumes once meeting mode has handled the event (answers may still be running)
            self.handled_ms[self.current] = (time.perf_counter() - started) * 1000

    async def send_chat(self, text: str) -> None:
        self.effects.append((self.current, "chat"))
        await self.inner.send_chat(text)

    async def speak(self, text: str) -> None:
        self.effects.append((self.current, "speak"))
        await self.inner.speak(text)

    async def stop_recording(self) -> None:
        await self.inner.stop_recording()

    async def switch_output(self, mode: str) -> None:
        await self.inner.switch_output(mode)

    async def leave(self) -> None:
        await self.inner.leave()

    def outcome(self, index: int) -> str:
        effects = [kind for i, kind in self.effects if i == index]
        if index > self.current:
            return "not_delivered"
        commands = [k for k in effects if k not in ("speak", "chat")]
        return commands[0] if commands else (effects[0] if effects else "silent")


async def run_sim(classifier: AddressedClassifier, script: Sequence[Step] = SCRIPT) -> list[Row]:
    clock = VirtualClock()
    fake = FakeMeetingTransport([Scripted(s.after_s, s.event) for s in script], clock=clock)
    transport = _Recorder(fake)
    decider = AddressedDecider(PERSONA.name, PERSONA.aliases, classifier, clock=clock)
    replies = [f"Reply {i}." for i in range(1, 20)]
    mode = MeetingMode(
        transport, PERSONA, decider, responder_from_lines(replies), on_event=transport.on_event, clock=clock
    )
    await mode.run()
    rows = []
    for i, step in enumerate(script):
        got = transport.outcome(i)
        speaker, text = _describe(step.event)
        rows.append(
            Row(i, speaker, text, step.expect, got, got == step.expect, transport.handled_ms.get(i), step.why)
        )
    return rows


async def command_during_answer_ms(answer_s: float = 2.0) -> float:
    """Real time: a buyer asks, and 0.3 s into a slow answer the host says "Eva, pause".

    Returns how long after the pause was delivered the agent was paused with the answer cancelled.
    """
    paused_at: list[float] = []
    delivered_at: list[float] = []

    class Probe(FakeMeetingTransport):
        async def events(self) -> AsyncIterator[TransportEvent]:
            async for event in super().events():
                if isinstance(event, Utterance) and "pause" in event.text:
                    delivered_at.append(time.perf_counter())
                yield event

        async def speak(self, text: str) -> None:
            if text == PAUSED_REPLY:
                paused_at.append(time.perf_counter())
            await super().speak(text)

    probe = Probe(
        [
            Scripted(0, BotStateChange(MeetingBotState.in_call)),
            Scripted(0, _say("Tom", "Eva, how do refunds work?")),
            Scripted(0.3, _say("Priya", "Eva, pause.", rep=True)),
            Scripted(answer_s + 0.5, _say("Tom", "ok")),
        ]
    )
    decider = AddressedDecider(PERSONA.name, PERSONA.aliases)
    mode = MeetingMode(probe, PERSONA, decider, responder_from_lines(["Long answer."], delay_s=answer_s))
    await mode.run()
    if not paused_at or not delivered_at or "Long answer." in probe.spoken:
        raise RuntimeError("pause did not cancel the answer in progress")
    return (paused_at[0] - delivered_at[0]) * 1000


def _describe(event: TransportEvent) -> tuple[str, str]:
    if isinstance(event, Utterance):
        return event.speaker_name, event.text
    if isinstance(event, ChatPost):
        return event.sender_name, f"(chat) {event.text}"
    if isinstance(event, BotStateChange):
        return "-", f"(bot state: {event.state.value})"
    return "-", f"({type(event).__name__})"


def summarize(rows: Sequence[Row], pause_during_answer_ms: float) -> dict[str, object]:
    handled = [r.handled_ms for r in rows if r.handled_ms is not None]
    commands = [r.handled_ms for r in rows if r.expect in ("pause", "resume", "stop_recording", "leave")]
    command_ms = [m for m in commands if m is not None] + [pause_during_answer_ms]
    return {
        "events": len(rows),
        "correct": sum(r.ok for r in rows),
        "handled_ms_p50": _r(percentile(handled, 0.5)),
        "handled_ms_max": _r(max(handled, default=None)),
        "pause_during_answer_ms": _r(pause_during_answer_ms),
        "command_ms_max": _r(max(command_ms)),
        "commands_within_1s": max(command_ms) < COMMAND_DEADLINE_MS,
    }


def _r(value: float | None) -> float | None:
    return None if value is None else round(value, 1)


def print_rows(rows: Sequence[Row]) -> None:
    print("| # | speaker | utterance | expected | got | ok | handled ms |")
    print("| --- | --- | --- | --- | --- | --- | --- |")
    for r in rows:
        ms = "-" if r.handled_ms is None else f"{r.handled_ms:.1f}"
        print(
            f"| {r.index} | {r.speaker} | {r.text} | {r.expect} | {r.got} "
            f"| {'yes' if r.ok else 'NO'} | {ms} |"
        )


async def _main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "--llm", help="Ollama model for the addressed classifier (default: scripted classifier)"
    )
    parser.add_argument("--ollama-url", default="http://127.0.0.1:11434")
    args = parser.parse_args(argv)
    if isinstance(sys.stdout, io.TextIOWrapper):
        sys.stdout.reconfigure(encoding="utf-8")  # Hindi rows on a cp1252 Windows console
    classifier: AddressedClassifier = ScriptedClassifier()
    if args.llm:
        from demo_agent.providers.llm import OllamaProvider

        classifier = LlmAddressedClassifier(OllamaProvider(args.ollama_url), args.llm, PERSONA.name)
    rows = await run_sim(classifier)
    print_rows(rows)
    summary = summarize(rows, await command_during_answer_ms())
    print(json.dumps(summary))
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    out = RESULTS_DIR / f"results-{datetime.now(UTC).strftime('%Y%m%d-%H%M%S')}.json"
    payload = {"classifier": args.llm or "scripted", "summary": summary, "rows": [asdict(r) for r in rows]}
    out.write_bytes(json.dumps(payload, indent=1).encode("utf-8"))
    print(f"results: {out}")
    return 0 if summary["correct"] == len(rows) else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
