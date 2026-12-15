"""Voice latency benchmark (task 0.6 steps 3-4): a test bot plays scripted WAV prompts into a LiveKit room.

Runs the cascaded pipeline in this process with a paced microphone and speaker (`voice/loopback.py`):
no LiveKit server or network, so WebRTC transport time (typically tens of ms) is not included.

    uv run python -m demo_agent.spikes.voice_bench --langs en hi --turns 30 --barge-in 5
    uv run python -m demo_agent.spikes.voice_bench --summarize ../../docs/spikes/voice/results-<stamp>.json

Measured per turn: end of the buyer's speech (last speech sample sent) -> first agent audio received,
plus the agent's own breakdown (end-of-turn delay, STT, LLM first token, TTS first byte) from the session's
`conversation_item_added` events. Barge-in: start of interrupting speech -> last agent audio heard.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
import time
import wave
from collections.abc import Sequence
from dataclasses import asdict, dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import numpy as np
from livekit.agents.metrics import LLMMetrics, TTSMetrics
from livekit.agents.voice.events import ConversationItemAddedEvent, MetricsCollectedEvent
from livekit.plugins import silero

from demo_agent.providers.llm import build_provider
from demo_agent.spikes.voice_agent import metrics_payload, room_overrides, voice_instructions
from demo_agent.spikes.voice_prompts import BARGE_IN, BUYER_VOICES, PROMPTS
from demo_agent.voice.loopback import (
    FRAME_MS,
    LOUD_RMS,
    SILENCE_GAP_S,
    InProcessInference,
    PacedMicrophone,
    PacedSpeaker,
    SpeechTimeline,
    local_turn_detector,
    rms,
)
from demo_agent.voice.models import models_dir
from demo_agent.voice.pipeline import AssembledSession, VoiceConfig, assemble_session
from demo_agent.voice.turn_taking import turn_taking_for

MIC_RATE = 24_000
TURN_DONE_GAP_S = 1.5
FIRST_AUDIO_TIMEOUT_S = 45.0
WARMUP_TIMEOUT_S = 300.0
TURN_TIMEOUT_S = 90.0
BARGE_IN_AFTER_S = 1.0  # interrupt this long after the agent starts speaking
RESULTS_DIR = Path(__file__).resolve().parents[4] / "docs" / "spikes" / "voice"


@dataclass(frozen=True)
class Combo:
    stt: str
    model: str  # whisper size, or "na"
    tts: str

    @property
    def name(self) -> str:
        stt = f"{self.stt}:{self.model}" if self.model != "na" else self.stt
        return f"{stt}+{self.tts}"

    def room(self, lang: str, run: str) -> str:
        return f"vb_{self.stt}_{self.model}_{self.tts}_{lang}_{run}"


COMBOS: tuple[Combo, ...] = (
    Combo("faster_whisper", "small", "piper"),
    Combo("faster_whisper", "small", "kokoro"),
    Combo("vosk", "na", "piper"),
    Combo("vosk", "na", "kokoro"),
)


# ---------------------------------------------------------------- audio helpers (pure)


def trim_silence(pcm16: bytes, rate: int, threshold: float = LOUD_RMS) -> bytes:
    """Cut leading and trailing frames quieter than `threshold`, so the last sample is end of speech."""
    step = rate * FRAME_MS // 1000 * 2
    frames = [pcm16[i : i + step] for i in range(0, len(pcm16), step)]
    loud = [i for i, f in enumerate(frames) if rms(f) >= threshold]
    return b"".join(frames[loud[0] : loud[-1] + 1]) if loud else b""


def write_wav(path: Path, pcm16: bytes, rate: int) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(rate)
        wav.writeframes(pcm16)


def read_wav(path: Path) -> tuple[bytes, int]:
    with wave.open(str(path), "rb") as wav:
        if wav.getnchannels() != 1 or wav.getsampwidth() != 2:
            raise ValueError(f"{path.name}: expected mono PCM16")
        return wav.readframes(wav.getnframes()), wav.getframerate()


def percentile(values: Sequence[float], q: float) -> float | None:
    if not values:
        return None
    ordered = sorted(values)
    k = (len(ordered) - 1) * q
    lo, hi = int(k), min(int(k) + 1, len(ordered) - 1)
    return ordered[lo] + (ordered[hi] - ordered[lo]) * (k - lo)


# ---------------------------------------------------------------- prompts


def prompt_dir(root: Path | None = None) -> Path:
    return (root or models_dir()) / "voice-prompts"


def prompts_ready(root: Path | None = None) -> bool:
    out = prompt_dir(root or models_dir())
    return all(
        (out / lang / f"{i:02d}.wav").exists() for lang in PROMPTS for i in range(len(PROMPTS[lang]) + 2)
    )


def make_prompts(root: Path | None = None) -> Path:
    """Synthesize every buyer line once with Kokoro (deterministic), trimmed, 24 kHz mono."""
    from kokoro_onnx import Kokoro  # local-voice extra

    models = root or models_dir()
    out = prompt_dir(models)
    kokoro = Kokoro(
        str(models / "kokoro" / "kokoro-v1.0.int8.onnx"), str(models / "kokoro" / "voices-v1.0.bin")
    )
    lines = {lang: [*PROMPTS[lang], *BARGE_IN[lang]] for lang in PROMPTS}
    for lang, texts in lines.items():
        voice, espeak = BUYER_VOICES[lang]
        for i, text in enumerate(texts):
            path = out / lang / f"{i:02d}.wav"
            if path.exists():
                continue
            samples, rate = kokoro.create(text, voice=voice, speed=1.0, lang=espeak)
            pcm = (np.clip(np.asarray(samples, dtype=np.float32), -1, 1) * 32767).astype(np.int16).tobytes()
            if rate != MIC_RATE:
                raise ValueError(f"unexpected Kokoro rate {rate}")
            write_wav(path, trim_silence(pcm, rate), rate)
    return out


# ---------------------------------------------------------------- bot


@dataclass
class TurnRow:
    combo: str
    lang: str
    turn: int
    ok: bool
    latency_ms: float | None = None  # first agent audio, a filler included
    answer_ms: float | None = None  # first audio of the answer itself
    filler: bool = False
    end_of_turn_ms: float | None = None
    transcription_ms: float | None = None
    llm_ttft_ms: float | None = None
    tts_ttfb_ms: float | None = None
    error: str = ""


@dataclass
class BargeRow:
    combo: str
    lang: str
    trial: int
    ok: bool
    stop_ms: float | None = None
    error: str = ""


class Harness:
    """One benchmark session: the cascaded pipeline wired to a paced mic and speaker in this process."""

    def __init__(self, built: AssembledSession) -> None:
        self.built = built
        self.timeline = SpeechTimeline()
        self.mic = PacedMicrophone(MIC_RATE)
        self.speaker = PacedSpeaker(built.tts.sample_rate, self.timeline)
        self.events: list[tuple[float, dict[str, Any]]] = []

    async def start(self) -> None:
        session = self.built.session
        session.input.audio = self.mic
        session.output.audio = self.speaker

        @session.on("metrics_collected")
        def _on_metrics(ev: MetricsCollectedEvent) -> None:
            m = ev.metrics
            if isinstance(m, LLMMetrics):
                self.events.append((time.monotonic(), {"type": "llm", "ttft": m.ttft}))
            elif isinstance(m, TTSMetrics):
                self.events.append((time.monotonic(), {"type": "tts", "ttfb": m.ttfb}))

        @session.on("conversation_item_added")
        def _on_item(ev: ConversationItemAddedEvent) -> None:
            role, metrics = getattr(ev.item, "role", None), getattr(ev.item, "metrics", None)
            if role in ("user", "assistant") and metrics:
                self.events.append((time.monotonic(), metrics_payload(str(role), metrics)))

        self.built.state.on_filler = lambda seconds: self.events.append(
            (time.monotonic(), {"type": "filler", "seconds": seconds})
        )
        await session.start(agent=self.built.agent)

    async def say(self, pcm16: bytes) -> tuple[float, float]:
        return await self.mic.say(pcm16)

    async def wait_first_audio(self, after: float, limit_s: float) -> float | None:
        deadline = time.monotonic() + limit_s
        while time.monotonic() < deadline:
            if (t := self.timeline.first_after(after)) is not None:
                return t
            await asyncio.sleep(0.02)
        return None

    async def wait_quiet(self, gap: float = TURN_DONE_GAP_S, limit_s: float = TURN_TIMEOUT_S) -> None:
        deadline = time.monotonic() + limit_s
        while time.monotonic() < deadline:
            last = self.timeline.last()
            if last is None or time.monotonic() - last >= gap:
                return
            await asyncio.sleep(0.05)

    def metrics_between(self, t0: float, t1: float) -> list[dict[str, Any]]:
        return [payload for t, payload in self.events if t0 <= t <= t1]

    async def close(self) -> None:
        await self.built.session.aclose()
        await self.speaker.aclose()


def fill_breakdown(row: TurnRow, payloads: list[dict[str, Any]]) -> TurnRow:
    """Copy the agent's own per-turn metrics (seconds) into the row (milliseconds)."""
    for p in payloads:
        kind = p.get("type")
        if kind == "filler":
            row.filler = True
        # Component metrics: the LLM's own first token and the TTS engine's first audio (node-level TTFT
        # counts a filler as the first token). Discarded preemptive generations come first, so the last
        # value before the answer is the one used.
        if kind == "llm":
            row.llm_ttft_ms = round(float(p["ttft"]) * 1000, 1)
        if kind == "tts" and row.tts_ttfb_ms is None:
            row.tts_ttfb_ms = round(float(p["ttfb"]) * 1000, 1)
        if kind != "turn_metrics":
            continue
        for key, attr in (
            ("end_of_turn_delay", "end_of_turn_ms"),
            ("transcription_delay", "transcription_ms"),
        ):
            if key in p and getattr(row, attr) is None:
                setattr(row, attr, round(float(p[key]) * 1000, 1))
    return row


@dataclass(frozen=True)
class Shared:
    """Loaded once per benchmark: VAD, turn-detector executor, LLM provider."""

    vad_model: Any
    inference: InProcessInference
    provider: Any
    llm_model: str


async def run_combo(
    combo: Combo, lang: str, turns: int, barge_ins: int, shared: Shared
) -> tuple[list[TurnRow], list[BargeRow]]:
    cfg = VoiceConfig.from_env().with_overrides(
        llm_model=shared.llm_model, **room_overrides(combo.room(lang, "bench"))
    )
    built = await assemble_session(
        cfg,
        instructions=voice_instructions(),
        llm_provider=shared.provider,
        vad_model=shared.vad_model,
        turn_detection=local_turn_detector(shared.inference),
        aec_warmup=False,  # no echo in-process; barge-in trials run after the warm-up window anyway
    )
    bot = Harness(built)
    wavs = [read_wav(prompt_dir() / lang / f"{i:02d}.wav")[0] for i in range(len(PROMPTS[lang]) + 2)]
    rows: list[TurnRow] = []
    barges: list[BargeRow] = []
    await bot.start()
    try:
        await _turn(bot, combo, lang, -1, wavs[0], WARMUP_TIMEOUT_S)  # warm-up: model load + prompt cache
        for i in range(turns):
            row = await _turn(bot, combo, lang, i, wavs[i % len(PROMPTS[lang])], FIRST_AUDIO_TIMEOUT_S)
            rows.append(row)
            print(json.dumps({"turn": asdict(row)}), flush=True)
        long_q, interrupt = wavs[len(PROMPTS[lang])], wavs[len(PROMPTS[lang]) + 1]
        for k in range(barge_ins):
            barge = await _barge_in(bot, combo, lang, k, long_q, interrupt)
            barges.append(barge)
            print(json.dumps({"barge_in": asdict(barge)}), flush=True)
    finally:
        await bot.close()
    return rows, barges


async def _turn(bot: Harness, combo: Combo, lang: str, i: int, wav: bytes, limit_s: float) -> TurnRow:
    await bot.wait_quiet()
    said_at = time.monotonic()
    _, eos = await bot.say(wav)
    first = await bot.wait_first_audio(eos, limit_s)
    if first is None:
        return TurnRow(combo.name, lang, i, ok=False, error="no agent audio")
    answer = await answer_start(bot, said_at, first, limit_s)
    await bot.wait_quiet()
    row = TurnRow(
        combo.name,
        lang,
        i,
        ok=True,
        latency_ms=round((first - eos) * 1000, 1),
        answer_ms=None if answer is None else round((answer - eos) * 1000, 1),
    )
    return fill_breakdown(row, bot.metrics_between(said_at, time.monotonic()))


async def answer_start(bot: Harness, said_at: float, first: float, limit_s: float) -> float | None:
    """With a filler, the answer is the first speech after the clip has played (played in order)."""
    events = bot.metrics_between(said_at, time.monotonic())
    filler_s = next((float(e.get("seconds", 0.0)) for e in events if e.get("type") == "filler"), None)
    return first if filler_s is None else await bot.wait_first_audio(first + filler_s, limit_s)


async def _barge_in(
    bot: Harness, combo: Combo, lang: str, k: int, question: bytes, interrupt: bytes
) -> BargeRow:
    await bot.wait_quiet()
    said_at = time.monotonic()
    _, eos = await bot.say(question)
    first = await bot.wait_first_audio(eos, FIRST_AUDIO_TIMEOUT_S)
    answer = None if first is None else await answer_start(bot, said_at, first, FIRST_AUDIO_TIMEOUT_S)
    if answer is None:
        return BargeRow(combo.name, lang, k, ok=False, error="no agent audio")
    await asyncio.sleep(max(0.0, answer + BARGE_IN_AFTER_S - time.monotonic()))
    if (last := bot.timeline.last()) is None or time.monotonic() - last > SILENCE_GAP_S:
        await bot.wait_quiet()
        return BargeRow(combo.name, lang, k, ok=False, error="answer ended before the interruption")
    start, _ = await bot.say(interrupt)
    await asyncio.sleep(3.0)
    # The speaker records when the session cut playback; silence detection is the fallback.
    cut = next((t for t in bot.speaker.cleared_at if t >= start), None)
    stop = cut if cut is not None else bot.timeline.stop_after(start, time.monotonic())
    await bot.wait_quiet()
    if stop is None:
        return BargeRow(combo.name, lang, k, ok=False, error="agent kept talking")
    return BargeRow(combo.name, lang, k, ok=True, stop_ms=round((stop - start) * 1000, 1))


# ---------------------------------------------------------------- report


def summarize(turns: list[dict[str, Any]], barges: list[dict[str, Any]]) -> str:
    lines = [
        "| Combination | Lang | Turns ok | First audio p50 | p90 | Answer p50 | p90 | Fillers | EOT p50 "
        "| STT p50 | LLM TTFT p50 | TTS TTFB p50 |",
        "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |",
    ]
    keys = sorted({(t["combo"], t["lang"]) for t in turns}, key=lambda k: (k[1], k[0]))
    for combo, lang in keys:
        rows = [t for t in turns if t["combo"] == combo and t["lang"] == lang]
        ok = [t for t in rows if t["ok"]]

        def p50(field_name: str, sample: list[dict[str, Any]] = ok) -> str:
            return _fmt(percentile([t[field_name] for t in sample if t.get(field_name) is not None], 0.5))

        lat = [t["latency_ms"] for t in ok]
        ans = [t["answer_ms"] for t in ok if t.get("answer_ms") is not None]
        lines.append(
            f"| {combo} | {lang} | {len(ok)}/{len(rows)} | {_fmt(percentile(lat, 0.5))} | "
            f"{_fmt(percentile(lat, 0.9))} | {_fmt(percentile(ans, 0.5))} | {_fmt(percentile(ans, 0.9))} | "
            f"{sum(t['filler'] for t in ok)} | {p50('end_of_turn_ms')} | "
            f"{p50('transcription_ms')} | {p50('llm_ttft_ms')} | {p50('tts_ttfb_ms')} |"
        )
    if barges:
        lines += [
            "",
            "| Combination | Lang | Barge-in ok | stop p50 ms | stop p90 ms | max ms |",
            "| --- | --- | --- | --- | --- | --- |",
        ]
        for combo, lang in sorted({(b["combo"], b["lang"]) for b in barges}, key=lambda k: (k[1], k[0])):
            rows = [b for b in barges if b["combo"] == combo and b["lang"] == lang]
            stops = [b["stop_ms"] for b in rows if b["ok"]]
            lines.append(
                f"| {combo} | {lang} | {len(stops)}/{len(rows)} | {_fmt(percentile(stops, 0.5))} | "
                f"{_fmt(percentile(stops, 0.9))} | {_fmt(max(stops) if stops else None)} |"
            )
    return "\n".join(lines)


def _fmt(value: float | None) -> str:
    return "-" if value is None else f"{value:.0f}"


# ---------------------------------------------------------------- CLI


def parse_args(argv: list[str]) -> argparse.Namespace:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--langs", nargs="+", default=["en", "hi"], choices=sorted(PROMPTS))
    p.add_argument("--combos", nargs="+", default=[c.name for c in COMBOS], choices=[c.name for c in COMBOS])
    p.add_argument("--turns", type=int, default=30)
    p.add_argument("--barge-in", type=int, default=5)
    p.add_argument("--llm", default=os.environ.get("LLM_FAST_MODEL", "ollama/qwen3:4b-instruct"))
    p.add_argument("--make-prompts", action="store_true", help="only synthesize the prompt WAVs")
    p.add_argument("--summarize", type=Path, help="print the tables for a results file and exit")
    return p.parse_args(argv)


async def _main(argv: list[str]) -> int:
    args = parse_args(argv)
    if args.summarize:
        data = json.loads(args.summarize.read_text(encoding="utf-8"))
        print(summarize(data["turns"], data["barge_ins"]))
        return 0
    if args.make_prompts or not prompts_ready():
        make_prompts()
    if args.make_prompts:
        return 0
    stamp = datetime.now(UTC).strftime("%Y%m%d-%H%M%S")
    turn = turn_taking_for("widget")
    shared = Shared(
        vad_model=silero.VAD.load(
            min_speech_duration=turn.min_speech_duration_s, min_silence_duration=turn.min_silence_duration_s
        ),
        inference=InProcessInference(),
        provider=build_provider(os.environ.get("OLLAMA_BASE_URL", "http://localhost:11434")),
        llm_model=args.llm,
    )
    turns: list[dict[str, Any]] = []
    barges: list[dict[str, Any]] = []
    import livekit.plugins.turn_detector  # noqa: F401  # registers the turn-detector runner

    await shared.inference.warm()
    out = RESULTS_DIR / f"results-{stamp}.json"
    for lang in args.langs:
        for combo in (c for c in COMBOS if c.name in args.combos):
            rows, barge_rows = await run_combo(combo, lang, args.turns, args.barge_in, shared)
            turns += [asdict(r) for r in rows]
            barges += [asdict(b) for b in barge_rows]
            out.parent.mkdir(parents=True, exist_ok=True)
            out.write_bytes(
                json.dumps({"started": stamp, "turns": turns, "barge_ins": barges}, indent=1).encode()
            )
    print(summarize(turns, barges))
    print(f"results: {out}")
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
