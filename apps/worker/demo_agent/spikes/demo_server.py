"""Phase 0 end-to-end demo (task 0.10): a buyer talks in a test page, the agent demos the fixture app.

    uv run --extra local-voice python -m demo_agent.spikes.demo_server
    then open http://127.0.0.1:8091/ (needs the fixture app on --base-url and Ollama)

One WebSocket per session carries everything, because WebRTC cannot run on this laptop (BLOCKERS B-003). The
production path is a LiveKit room; the session code (voice pipeline, agent loop, executor, screencast) is the
same. Protocol (binary messages start with a kind byte):
  page -> server  binary: mono PCM16 little-endian at 16 kHz (microphone)
                  text:   {"type": "text", "text": "..."} (typed message)
  server -> page  binary: 0x01 + JPEG (screen frame),
                          0x02 + PCM16 at `audio_rate` (agent voice, sent at real-time pace)
                  text:   {"type": "hello" | "state" | "caption" | "clear" | "guardrail" | "error", ...}
Binds 127.0.0.1 only and accepts WebSocket connections only from its own page (Origin check), so other sites
open in the same browser cannot drive the agent. One session at a time (hard rule 6: one browser context).
"""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import json
import os
import sys
import time
import wave
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field, replace
from pathlib import Path
from typing import Any

import numpy as np
import structlog
from aiohttp import WSMsgType, web
from livekit import rtc
from livekit.agents.voice.events import (
    AgentStateChangedEvent,
    ConversationItemAddedEvent,
    UserInputTranscribedEvent,
)

from demo_agent.agent import prompts
from demo_agent.agent.loop import AgentLoop, TurnResult
from demo_agent.browser.executor import ActionExecutor
from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import login
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.browser.screencast import CdpScreencast
from demo_agent.knowledge.map_client import load_map
from demo_agent.providers.llm import ChatMessage, LlmProvider, build_provider
from demo_agent.providers.secrets import FileSecretStore, SecretStore
from demo_agent.spikes.browser import CREDENTIAL_REF, DEFAULT_VAULT, FIXTURE_MAP, REPO_ROOT
from demo_agent.tools import registry
from demo_agent.voice.agent_bridge import AgentLoopLLM
from demo_agent.voice.loopback import PacedSpeaker, SpeechTimeline
from demo_agent.voice.pipeline import AssembledSession, VoiceConfig, assemble_session
from demo_agent.voice.stream_io import StreamMicrophone

log = structlog.get_logger(__name__)

PAGE = REPO_ROOT / "apps" / "widget" / "dev" / "demo-test.html"
MIC_RATE = 16_000
SCREEN_FPS = 10
KIND_FRAME = 1
KIND_AUDIO = 2
MAX_TEXT_CHARS = 500
GREETING = (
    "Hi, I'm Ava, an AI assistant. I'm signed in to Fixture Co's app and can show you around. "
    "What would you like to see first?"
)
RUN_GAP_S = 0.1  # a chunk this close after the previous one from the same source continues its run
OUT_QUEUE = 400  # messages waiting for the page (~8 s of agent audio); more means the page stopped reading
SCREEN_SKIP_AT = 20  # skip screen frames while this many messages wait: audio and captions go first
CLOSE_STEP_S = 10.0
VOICE_INSTRUCTIONS = "Speak the agent's lines."  # the agent loop writes the lines (voice/agent_bridge.py)


# ---------------------------------------------------------------- audio recording (for the demo video)


@dataclass
class _Run:
    """One stretch of continuous audio from one source, resampled as a whole (no per-chunk clicks)."""

    start_s: float
    rate: int
    pcm: bytearray

    @property
    def end_s(self) -> float:
        return self.start_s + len(self.pcm) / 2 / self.rate


@dataclass
class AudioRecorder:
    """Mixes buyer and agent audio onto one mono track, each run placed at the time it was heard."""

    rate: int = 16_000
    t0: float = field(default_factory=time.monotonic)
    runs: list[_Run] = field(default_factory=list)
    _last: dict[str, _Run] = field(default_factory=dict)

    def add(self, pcm16: bytes, rate: int, at: float | None = None, source: str = "agent") -> None:
        t = (time.monotonic() if at is None else at) - self.t0
        last = self._last.get(source)
        if last is not None and last.rate == rate and t - last.end_s <= RUN_GAP_S:
            last.pcm.extend(pcm16)  # continues (or arrived in a burst after) the previous chunk: queue it
            return
        run = _Run(max(t, 0.0), rate, bytearray(pcm16))
        self.runs.append(run)
        self._last[source] = run

    def mix(self) -> np.ndarray[Any, np.dtype[np.int16]]:
        if not self.runs:
            return np.zeros(0, dtype=np.int16)
        placed = [
            (round(r.start_s * self.rate), _resample(bytes(r.pcm), r.rate, self.rate)) for r in self.runs
        ]
        out = np.zeros(max(start + len(samples) for start, samples in placed), dtype=np.float32)
        for start, samples in placed:
            out[start : start + len(samples)] += samples  # sources overlap when the buyer barges in
        return np.clip(out, -32768, 32767).astype(np.int16)

    def write_wav(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        with wave.open(str(path), "wb") as w:
            w.setnchannels(1)
            w.setsampwidth(2)
            w.setframerate(self.rate)
            w.writeframes(self.mix().tobytes())


def _resample(pcm16: bytes, rate: int, target: int) -> np.ndarray[Any, np.dtype[np.float32]]:
    samples = np.frombuffer(pcm16, dtype=np.int16).astype(np.float32)
    if rate == target or not len(samples):
        return samples
    n = max(1, round(len(samples) * target / rate))
    positions = np.minimum(np.arange(n) * (rate / target), len(samples) - 1)  # same time scale as the source
    resampled: np.ndarray[Any, np.dtype[np.float32]] = np.interp(
        positions, np.arange(len(samples)), samples
    ).astype(np.float32)
    return resampled


# ---------------------------------------------------------------- one session


@dataclass(frozen=True)
class DemoSettings:
    base_url: str = "http://127.0.0.1:4000"
    vault: Path = DEFAULT_VAULT
    llm_model: str = "ollama/qwen3:4b-instruct"
    strong_model: str = ""
    headless: bool = True
    record: bool = False


@dataclass
class Shared:
    """Loaded once per server: voice models, the LLM provider, the secret store."""

    vad_model: Any
    turn_detection: object | None
    provider: LlmProvider
    secrets: SecretStore


Send = Callable[[bytes | str], Awaitable[None]]


class DemoSession:
    """Browser + agent loop + voice pipeline + screencast for one WebSocket (hard rule 6)."""

    def __init__(
        self,
        send: Send,
        shared: Shared,
        settings: DemoSettings,
        on_overflow: Callable[[], None] | None = None,
    ) -> None:
        self._send_raw = send
        self._shared = shared
        self._settings = settings
        self._on_overflow = on_overflow
        self._out: asyncio.Queue[bytes | str] = asyncio.Queue(maxsize=OUT_QUEUE)
        self._sender: asyncio.Task[None] | None = None
        self._tasks: set[asyncio.Task[None]] = set()
        self.closed = False
        self.overflowed = False
        self.mic = StreamMicrophone(MIC_RATE)
        self.recorder = AudioRecorder() if settings.record else None
        self.turns: list[tuple[str, TurnResult]] = []
        self.blocked = 0
        self.runtime: BrowserRuntime | None = None
        self.voice: AssembledSession | None = None
        self.bridge: AgentLoopLLM | None = None
        self.speaker: PacedSpeaker | None = None
        self._cast: CdpScreencast | None = None

    def post(self, message: bytes | str) -> None:
        """Queues a message for the page; one sender task keeps the order. Safe from sync callbacks."""
        if self.closed:
            return
        if self._sender is None:
            self._sender = asyncio.ensure_future(self._send_loop())
        try:
            self._out.put_nowait(message)
        except asyncio.QueueFull:
            if not self.overflowed:
                self.overflowed = True
                log.warning("demo.page_not_reading", queued=OUT_QUEUE)
                if self._on_overflow is not None:
                    self._on_overflow()

    def post_json(self, **payload: Any) -> None:
        self.post(json.dumps(payload))

    @property
    def backlog(self) -> int:
        return self._out.qsize()

    async def _send_loop(self) -> None:
        while True:
            message = await self._out.get()
            await self._send_raw(message)

    def _spawn(self, coro: Awaitable[None]) -> None:
        if self.closed:
            return
        task = asyncio.ensure_future(coro)
        self._tasks.add(task)
        task.add_done_callback(self._done)

    def _done(self, task: asyncio.Task[None]) -> None:
        self._tasks.discard(task)
        if not task.cancelled() and (exc := task.exception()) is not None:
            log.warning("demo.task_failed", error=type(exc).__name__)

    async def start(self) -> None:
        self.post_json(type="state", agent="starting")
        await self._start_browser()
        await self._start_voice()
        self._spawn(self._stream_screen())
        assert self.voice is not None
        self.voice.session.say(GREETING)

    async def _start_browser(self) -> None:
        s = self._settings
        product_map = load_map(FIXTURE_MAP, s.base_url)

        def on_event(event_type: str, _payload: dict[str, Any]) -> None:
            if event_type == "guardrail.blocked":
                self.blocked += 1
                self.post_json(type="guardrail")  # payload stays server-side

        guard = Guardrails(product_map.forbidden, product_map.url_allowlist, product_map.base_url, "widget")
        self.runtime = BrowserRuntime(product_map, guard, on_event)
        executor = ActionExecutor(self.runtime, guard, product_map, on_event, show_typing=True)
        page = await self.runtime.start(headless=s.headless)
        await login(page, product_map, await self._shared.secrets.get_login(CREDENTIAL_REF))

        async def observe() -> str:
            return (await executor.observe()).text

        loop = AgentLoop(
            self._shared.provider,
            registry.for_channel("widget", only=registry.BROWSER_TOOLS),
            executor.execute,
            observe,
            prompts.PromptContext(product_map=product_map, tenant_name="Fixture Co"),
            fast_model=s.llm_model,
            strong_model=s.strong_model or s.llm_model,
        )
        loop.state.history.append(ChatMessage(role="assistant", content=GREETING))
        self.bridge = AgentLoopLLM(loop, s.llm_model, on_turn=lambda u, r: self.turns.append((u, r)))
        self._cast = CdpScreencast(page)

    async def _start_voice(self) -> None:
        assert self.bridge is not None
        # Tools act on the real product: no preemptive generation (it would run actions on a guess).
        cfg = replace(VoiceConfig.from_env(), languages=("en",), default_language="en", preemptive=False)
        self.voice = await assemble_session(
            cfg,
            instructions=VOICE_INSTRUCTIONS,
            llm_provider=self._shared.provider,
            vad_model=self._shared.vad_model,
            turn_detection=self._shared.turn_detection,
            llm_engine=self.bridge,
        )
        rate = self.voice.tts.sample_rate
        speaker = self.speaker = PacedSpeaker(
            rate, SpeechTimeline(), on_frame=lambda f: self._agent_audio(f, rate), on_clear=self._cleared
        )
        session = self.voice.session
        session.input.audio = self.mic
        session.output.audio = speaker

        @session.on("agent_state_changed")
        def _state(ev: AgentStateChangedEvent) -> None:
            self.post_json(type="state", agent=ev.new_state)

        @session.on("user_input_transcribed")
        def _heard(ev: UserInputTranscribedEvent) -> None:
            if ev.transcript.strip():
                self.post_json(type="caption", role="buyer", text=ev.transcript, final=ev.is_final)

        @session.on("conversation_item_added")
        def _said(ev: ConversationItemAddedEvent) -> None:
            text = getattr(ev.item, "text_content", None)
            if getattr(ev.item, "role", None) == "assistant" and text:
                self.post_json(type="caption", role="agent", text=text, final=True)

        await session.start(agent=self.voice.agent)
        self.post_json(type="hello", audio_rate=rate, mic_rate=MIC_RATE)

    def _agent_audio(self, frame: rtc.AudioFrame, rate: int) -> None:
        pcm = bytes(frame.data)
        if self.recorder is not None:
            self.recorder.add(pcm, rate)
        self.post(bytes([KIND_AUDIO]) + pcm)

    def _cleared(self) -> None:
        self.post_json(type="clear")

    async def _stream_screen(self) -> None:
        assert self._cast is not None
        try:
            await self._cast.start()
            last = 0.0
            async for jpeg, _received in self._cast.jpeg_frames():
                now = time.monotonic()
                if now - last < 1 / SCREEN_FPS or self.backlog >= SCREEN_SKIP_AT:
                    continue  # newest-only source: the next frame replaces this one anyway
                last = now
                self.post(bytes([KIND_FRAME]) + jpeg)
        except Exception as exc:
            log.warning("demo.screen_failed", error=type(exc).__name__)
            self.post_json(type="error", message="The live screen stopped. The conversation can continue.")

    def on_mic(self, pcm16: bytes) -> None:
        if self.recorder is not None:
            self.recorder.add(pcm16, MIC_RATE, at=time.monotonic() + self.mic.buffered_s, source="buyer")
        self.mic.feed(pcm16)

    def on_text(self, raw: str) -> None:
        try:
            message = json.loads(raw)
        except json.JSONDecodeError:
            return
        if not isinstance(message, dict) or message.get("type") != "text" or self.voice is None:
            return
        text = str(message.get("text") or "").strip()[:MAX_TEXT_CHARS]
        if text:
            self.post_json(type="caption", role="buyer", text=text, final=True)
            self.voice.session.interrupt()
            self.voice.session.generate_reply(user_input=text)

    async def close(self) -> None:
        """Each step runs even if an earlier one failed or hung; never raises."""
        self.closed = True
        steps: list[tuple[str, Callable[[], Awaitable[None]] | None]] = [
            ("screencast", self._cast.stop if self._cast else None),
            ("speaker", self.speaker.aclose if self.speaker else None),
            ("voice", self.voice.session.aclose if self.voice else None),
            ("agent", self.bridge.cancel if self.bridge else None),
            ("browser", self.runtime.close if self.runtime else None),
        ]
        for name, step in steps:
            if step is None:
                continue
            try:
                async with asyncio.timeout(CLOSE_STEP_S):
                    await step()
            except Exception as exc:  # includes TimeoutError
                log.warning("demo.close_step_failed", step=name, error=type(exc).__name__)
        pending = [*self._tasks, *([self._sender] if self._sender else [])]
        for task in pending:
            task.cancel()
        await asyncio.gather(*pending, return_exceptions=True)


# ---------------------------------------------------------------- HTTP / WebSocket server


class DemoServer:
    def __init__(self, shared: Shared, settings: DemoSettings, port: int) -> None:
        self.shared = shared
        self.settings = settings
        self.port = port
        self.busy = False
        self.last_session: DemoSession | None = None
        self.app = web.Application()
        self.app.router.add_get("/", self.page)
        self.app.router.add_get("/ws", self.websocket)

    @property
    def origins(self) -> frozenset[str]:
        return frozenset({f"http://127.0.0.1:{self.port}", f"http://localhost:{self.port}"})

    async def page(self, _request: web.Request) -> web.StreamResponse:
        return web.FileResponse(PAGE, headers={"Cache-Control": "no-store"})

    async def websocket(self, request: web.Request) -> web.StreamResponse:
        if request.headers.get("Origin") not in self.origins:
            raise web.HTTPForbidden(text="unknown origin")
        ws = web.WebSocketResponse(max_msg_size=4 * 1024 * 1024)
        await ws.prepare(request)
        if self.busy:
            await ws.close(code=4409, message=b"a session is already running")
            return ws

        async def send(message: bytes | str) -> None:
            if ws.closed:
                return
            if isinstance(message, bytes):
                await ws.send_bytes(message)
            else:
                await ws.send_str(message)

        self.busy = True
        try:
            await self._run_session(ws, send)
        finally:
            self.busy = False
            await ws.close()
        return ws

    async def _run_session(self, ws: web.WebSocketResponse, send: Send) -> None:
        closing: list[asyncio.Task[bool]] = []

        def overflow() -> None:
            closing.append(asyncio.ensure_future(ws.close(code=4408, message=b"page stopped reading")))

        session = DemoSession(send, self.shared, self.settings, on_overflow=overflow)
        self.last_session = session
        try:
            try:
                await session.start()
            except Exception as exc:
                log.warning("demo.session_start_failed", error=type(exc).__name__)
                await send(json.dumps({"type": "error", "message": "The demo session failed to start."}))
                return
            async for msg in ws:
                try:
                    if msg.type == WSMsgType.BINARY:
                        session.on_mic(msg.data)
                    elif msg.type == WSMsgType.TEXT:
                        session.on_text(msg.data)
                except Exception as exc:  # one bad message must not end the demo
                    log.warning("demo.message_failed", error=type(exc).__name__)
        finally:
            await session.close()

    async def start(self) -> web.AppRunner:
        runner = web.AppRunner(self.app)
        await runner.setup()
        await web.TCPSite(runner, "127.0.0.1", self.port).start()
        return runner


async def load_shared(vault: Path, ollama_url: str) -> Shared:
    """Loads the voice models once (seconds); call before accepting connections."""
    import livekit.plugins.turn_detector  # noqa: F401  # registers the turn-detector runner
    from livekit.plugins import silero

    from demo_agent.voice.loopback import InProcessInference, local_turn_detector
    from demo_agent.voice.turn_taking import turn_taking_for

    turn = turn_taking_for("widget")
    vad_model = await asyncio.to_thread(
        silero.VAD.load,
        min_speech_duration=turn.min_speech_duration_s,
        min_silence_duration=turn.min_silence_duration_s,
    )
    inference = InProcessInference()
    await inference.warm()
    return Shared(
        vad_model, local_turn_detector(inference), build_provider(ollama_url), FileSecretStore(vault)
    )


def parse_args(argv: list[str]) -> argparse.Namespace:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--port", type=int, default=8091)
    p.add_argument("--base-url", default="http://127.0.0.1:4000")
    p.add_argument("--vault", type=Path, default=DEFAULT_VAULT)
    p.add_argument("--llm", default=os.environ.get("LLM_FAST_MODEL", "ollama/qwen3:4b-instruct"))
    p.add_argument("--ollama-url", default=os.environ.get("OLLAMA_BASE_URL", "http://127.0.0.1:11434"))
    p.add_argument("--headed", action="store_true", help="show the agent's own browser window")
    return p.parse_args(argv)


async def _main(argv: list[str]) -> int:
    args = parse_args(argv)
    settings = DemoSettings(args.base_url, args.vault, args.llm, headless=not args.headed)
    server = DemoServer(await load_shared(args.vault, args.ollama_url), settings, args.port)
    runner = await server.start()
    print(f"demo: open http://127.0.0.1:{args.port}/", flush=True)
    try:
        await asyncio.Event().wait()
    finally:
        await runner.cleanup()
    return 0


if __name__ == "__main__":
    with contextlib.suppress(KeyboardInterrupt):
        sys.exit(asyncio.run(_main(sys.argv[1:])))
