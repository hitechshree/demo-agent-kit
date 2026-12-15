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
from demo_agent.meeting.mode import MeetingMode, MeetingPersona, responder_from_lines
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
    Step(5, _say("Tom", "So I was wondering, hey Eve, what about reports?"), "speak", "'hey <name>', fuzzy"),
    Step(25, _say("Priya", "Let's talk about Eva's rollout later.", rep=True), "silent", "about the agent"),
    Step(3, _say("Priya", "Eva, pause for a moment.", rep=True), "pause", "command"),
    Step(3, _say("Tom", "Eva, what's the pricing?"), "silent", "paused: only commands"),
    Step(3, _say("Priya", "Eva, you can continue.", rep=True), "resume", "command"),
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
    """Wraps the fake transport and notes, per event, what meeting mode did and how long it took."""

    def __init__(self, inner: FakeMeetingTransport, mode_ref: list[MeetingMode]) -> None:
        self.inner = inner
        self._mode_ref = mode_ref
        self.delivered: list[tuple[int, str, float]] = []  # (step index, outcome, handled ms)

    @property
    def bot_participant_id(self) -> str:
        return self.inner.bot_participant_id

    async def events(self) -> AsyncIterator[TransportEvent]:
        index = 0
        async for event in self.inner.events():
            before = self._snapshot()
            started = time.perf_counter()
            yield event  # resumes once meeting mode has fully handled the event
            handled_ms = (time.perf_counter() - started) * 1000
            self.delivered.append((index, self._outcome(before), handled_ms))
            index += 1
        if index < len(SCRIPT) and self.inner.left:
            return

    def _snapshot(self) -> tuple[int, int, int]:
        mode = self._mode_ref[0]
        return len(self.inner.spoken), len(self.inner.chat), len(mode.state.commands)

    def _outcome(self, before: tuple[int, int, int]) -> str:
        spoken, chat, commands = self._snapshot()
        if commands > before[2]:
            return self._mode_ref[0].state.commands[-1][0].value
        if spoken > before[0]:
            return "speak"
        if chat > before[1]:
            return "chat"
        return "silent"

    async def send_chat(self, text: str) -> None:
        await self.inner.send_chat(text)

    async def speak(self, text: str) -> None:
        await self.inner.speak(text)

    async def leave(self) -> None:
        await self.inner.leave()


async def run_sim(classifier: AddressedClassifier, script: Sequence[Step] = SCRIPT) -> list[Row]:
    clock = VirtualClock()
    fake = FakeMeetingTransport([Scripted(s.after_s, s.event) for s in script], clock=clock)
    mode_ref: list[MeetingMode] = []
    transport = _Recorder(fake, mode_ref)
    decider = AddressedDecider(PERSONA.name, PERSONA.aliases, classifier, clock=clock)
    replies = [f"Reply {i}." for i in range(1, 20)]
    mode = MeetingMode(transport, PERSONA, decider, responder_from_lines(replies), clock=clock)
    mode_ref.append(mode)
    await mode.run()
    delivered = {i: (outcome, ms) for i, outcome, ms in transport.delivered}
    rows = []
    for i, step in enumerate(script):
        got, ms = delivered.get(i, ("not_delivered", None))
        speaker, text = _describe(step.event)
        rows.append(Row(i, speaker, text, step.expect, got, got == step.expect, ms, step.why))
    return rows


def _describe(event: TransportEvent) -> tuple[str, str]:
    if isinstance(event, Utterance):
        return event.speaker_name, event.text
    if isinstance(event, ChatPost):
        return event.sender_name, f"(chat) {event.text}"
    return "-", f"(bot state: {event.state.value})"


def summarize(rows: Sequence[Row]) -> dict[str, object]:
    handled = [r.handled_ms for r in rows if r.handled_ms is not None]
    commands = [r.handled_ms for r in rows if r.expect in ("pause", "resume", "stop_recording", "leave")]
    command_ms = [m for m in commands if m is not None]
    return {
        "events": len(rows),
        "correct": sum(r.ok for r in rows),
        "handled_ms_p50": _r(percentile(handled, 0.5)),
        "handled_ms_max": _r(max(handled, default=None)),
        "command_ms_max": _r(max(command_ms, default=None)),
        "commands_within_1s": all(m < COMMAND_DEADLINE_MS for m in command_ms),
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
    classifier: AddressedClassifier = ScriptedClassifier()
    if args.llm:
        from demo_agent.providers.llm import OllamaProvider

        classifier = LlmAddressedClassifier(OllamaProvider(args.ollama_url), args.llm, PERSONA.name)
    rows = await run_sim(classifier)
    print_rows(rows)
    summary = summarize(rows)
    print(json.dumps(summary))
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    out = RESULTS_DIR / f"results-{datetime.now(UTC).strftime('%Y%m%d-%H%M%S')}.json"
    payload = {"classifier": args.llm or "scripted", "summary": summary, "rows": [asdict(r) for r in rows]}
    out.write_bytes(json.dumps(payload, indent=1).encode("utf-8"))
    print(f"results: {out}")
    return 0 if summary["correct"] == len(rows) else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
