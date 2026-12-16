"""Per-turn latency (04-worker.md section 11): the timeline of one buyer turn, its spans and `turn.latency`.

Marks are `time.monotonic_ns()` values. Spans get wall-clock times converted from them, so the trace shows
the real order: `turn` (root) -> `vad.eos`, `stt.final`, `llm.first_token`, `tts.first_audio`; the
`tool.<name>` and `observe` spans are opened live by the brain while the turn span is current.

`turn.latency` (01-contracts.md section 4) is emitted for voice turns only: Core.Api turns it into
`voice_turn_latency_ms` / `voice_turn_stage_ms` (ADR 0022), which a typed turn would distort.
"""

from __future__ import annotations

import time
from collections.abc import Callable, Iterator
from contextlib import contextmanager
from dataclasses import dataclass
from typing import Any

from opentelemetry import trace
from opentelemetry.trace import Span, Tracer

TRACER_NAME = "demo_agent.worker"
NS_PER_MS = 1_000_000


def tracer() -> Tracer:
    """The worker tracer on the global provider (a no-op until an SDK provider is installed)."""
    return trace.get_tracer(TRACER_NAME)


@dataclass
class TurnTimeline:
    """Marks of one turn. `eos_ns`/`stt_final_ns` exist for voice turns only."""

    turn_id: str
    voice: bool
    started_ns: int
    eos_ns: int | None = None
    stt_final_ns: int | None = None
    llm_request_ns: int | None = None
    llm_first_token_ns: int | None = None
    first_audio_ns: int | None = None  # filler or answer, whichever played first
    answer_audio_ns: int | None = None  # first audio of the answer itself
    ended_ns: int | None = None
    filler: bool = False

    def mark_llm(self, request_ns: int, first_token_ns: int) -> None:
        """Only the turn's first model call counts."""
        if self.llm_first_token_ns is None:
            self.llm_request_ns = request_ns
            self.llm_first_token_ns = first_token_ns

    def mark_audio(self, at_ns: int, filler: bool) -> None:
        if self.first_audio_ns is None:
            self.first_audio_ns = at_ns
        if filler:
            self.filler = True
        elif self.answer_audio_ns is None:
            self.answer_audio_ns = at_ns

    @property
    def origin_ns(self) -> int:
        """Where the buyer's wait starts: end of speech for voice, the message for chat."""
        return self.eos_ns if self.eos_ns is not None else self.started_ns

    def latency_payload(self) -> dict[str, Any] | None:
        """`turn.latency` payload, or None for a turn that is not a voice turn or never produced audio."""
        if not self.voice or self.first_audio_ns is None:
            return None
        stt = self.stt_final_ns if self.stt_final_ns is not None else self.started_ns
        payload: dict[str, Any] = {
            "eos_to_stt_ms": _ms(self.origin_ns, stt),
            "stt_to_llm_first_token_ms": _ms(stt, self.llm_first_token_ns),
            "llm_to_tts_first_audio_ms": _ms(self.llm_first_token_ns, self.answer_audio_ns),
            "total_ms": _ms(self.origin_ns, self.first_audio_ns),
            "filler": self.filler,
        }
        return payload


def _ms(start: int | None, end: int | None) -> int | None:
    if start is None or end is None:
        return None
    return max(0, (end - start) // NS_PER_MS)


class TurnSpans:
    """Opens the root `turn` span and records the stage spans with their measured times when it ends."""

    def __init__(
        self,
        tracer_: Tracer | None = None,
        mono_ns: Callable[[], int] = time.monotonic_ns,
        wall_ns: Callable[[], int] = time.time_ns,
    ) -> None:
        self._tracer = tracer_ or tracer()
        self._offset = wall_ns() - mono_ns()  # monotonic -> wall clock (spans need epoch nanoseconds)
        self._mono = mono_ns

    def _wall(self, mono: int) -> int:
        return mono + self._offset

    def begin(self, timeline: TurnTimeline, channel: str) -> Span:
        return self._tracer.start_span(
            "turn",
            start_time=self._wall(timeline.origin_ns),
            attributes={"turn_id": timeline.turn_id, "channel": channel, "voice": timeline.voice},
        )

    @contextmanager
    def current(self, span: Span) -> Iterator[None]:
        """Makes `span` the parent of spans opened inside (tools, observe)."""
        with trace.use_span(span, end_on_exit=False):
            yield

    def finish(self, timeline: TurnTimeline, span: Span, interrupted: bool = False) -> None:
        end = timeline.ended_ns or self._mono()
        stages = (
            ("vad.eos", timeline.eos_ns, timeline.started_ns),
            ("stt.final", timeline.eos_ns, timeline.stt_final_ns),
            ("llm.first_token", timeline.llm_request_ns, timeline.llm_first_token_ns),
            ("tts.first_audio", timeline.llm_first_token_ns, timeline.answer_audio_ns),
        )
        ctx = trace.set_span_in_context(span)
        for name, start, stop in stages:
            if start is None or stop is None or stop < start:
                continue
            child = self._tracer.start_span(name, context=ctx, start_time=self._wall(start))
            child.end(end_time=self._wall(stop))
        span.set_attribute("interrupted", interrupted)
        span.set_attribute("filler", timeline.filler)
        span.end(end_time=self._wall(max(end, timeline.origin_ns)))

    @contextmanager
    def stage(self, name: str) -> Iterator[Span]:
        """A live child span of the current span (`tool.<name>`, `observe`)."""
        with self._tracer.start_as_current_span(name) as span:
            yield span
