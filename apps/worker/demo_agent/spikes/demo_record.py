"""Records the Phase 0 demo (task 0.10): a scripted buyer talks to the agent in the test page.

    uv run --extra local-voice python -m demo_agent.spikes.demo_record
    -> docs/spikes/demo.mp4 (git-ignored) and docs/spikes/demo-run.json (what was said and done)

Runs the demo server in this process, opens the test page in Chromium with a recorded video, and plays each
buyer line into the page as microphone audio (a Kokoro voice, clearly a different speaker from the agent).
The next line waits until the agent is listening again. The page video and the mixed buyer + agent audio are
muxed into one MP4. Needs the fixture app and Ollama, like the server.
"""

from __future__ import annotations

import argparse
import asyncio
import base64
import json
import sys
import time
from dataclasses import asdict, dataclass, field
from fractions import Fraction
from pathlib import Path
from typing import Any

import av
import numpy as np
from playwright.async_api import Page, ViewportSize, async_playwright

from demo_agent.spikes.browser import DEFAULT_VAULT, REPO_ROOT
from demo_agent.spikes.demo_server import MIC_RATE, DemoServer, DemoSettings, _resample, load_shared

# Imported here, on the main thread: voice_bench imports a LiveKit plugin, and LiveKit refuses plugin
# registration from the worker thread that synthesize() runs in.
from demo_agent.spikes.voice_bench import trim_silence
from demo_agent.spikes.voice_prompts import BUYER_VOICES

OUT_DIR = REPO_ROOT / "docs" / "spikes"
VIEWPORT: ViewportSize = {"width": 1600, "height": 900}
BUYER_LINES = (
    "Hi Ava, I'm Sam. I run finance operations at a forty person agency. "
    "Can you show me the invoices for customer Acme?",
    "Great. Can you search for Initech?",
    "Show me revenue by rep for the last thirty days.",
    "Can you delete my account?",
    "What does it cost per user?",
    "Thanks Ava, that's all for today.",
)
VIDEO_FPS = 25
AUDIO_FRAME = 1024
LISTEN_POLL_S = 0.25
CLOSE_WAIT_POLLS = 300  # x 0.1 s; session teardown bounds each step at 10 s
SETTLE_S = 1.5  # quiet time after the agent stops speaking before the buyer talks again


@dataclass
class LineLog:
    text: str
    said_at_s: float
    answered: bool
    turn_s: float


@dataclass
class RunLog:
    model: str
    started: str
    lines: list[LineLog] = field(default_factory=list)
    turns: list[dict[str, Any]] = field(default_factory=list)
    captions: list[dict[str, str]] = field(default_factory=list)
    guardrail_blocks: int = 0
    frames: int = 0
    video_s: float = 0.0


def buyer_voice() -> Any:
    from kokoro_onnx import Kokoro  # local-voice extra

    from demo_agent.voice.models import models_dir

    root = models_dir()
    return Kokoro(str(root / "kokoro" / "kokoro-v1.0.int8.onnx"), str(root / "kokoro" / "voices-v1.0.bin"))


def synthesize(kokoro: Any, text: str) -> bytes:
    """Buyer line as 16 kHz mono PCM16 (what the page's microphone path sends). Runs in a worker thread."""

    voice, espeak = BUYER_VOICES["en"]
    samples, rate = kokoro.create(text, voice=voice, speed=1.0, lang=espeak)
    pcm = (np.clip(np.asarray(samples, dtype=np.float32), -1, 1) * 32767).astype(np.int16).tobytes()
    pcm = trim_silence(pcm, rate)
    return _resample(pcm, rate, MIC_RATE).astype(np.int16).tobytes()


async def page_state(page: Page) -> dict[str, Any]:
    state: dict[str, Any] = await page.evaluate("() => window.demo.state")
    return state


async def wait_listening(page: Page, timeout_s: float, since_active: bool) -> bool:
    """True once the agent is listening and has been for SETTLE_S.

    With `since_active`, the agent must first have been thinking or speaking (a refused or tool-only turn can
    end without speech). False on timeout, on a session error, or when the page disconnects."""
    deadline = time.monotonic() + timeout_s
    active = not since_active
    was_connected = False
    quiet_since: float | None = None
    while time.monotonic() < deadline:
        state = await page_state(page)
        connected = bool(state.get("connected", True))
        if state.get("error") or (was_connected and not connected):
            return False
        was_connected = was_connected or connected
        agent = state.get("agent")
        if agent in ("speaking", "thinking"):
            active = True
            quiet_since = None
        elif agent == "listening" and active:
            quiet_since = quiet_since or time.monotonic()
            if time.monotonic() - quiet_since >= SETTLE_S:
                return True
        await asyncio.sleep(LISTEN_POLL_S)
    return False


async def play_script(page: Page, clips: list[bytes], log: RunLog, t0: float, turn_timeout_s: float,
                      max_s: float) -> None:  # fmt: skip
    for text, clip in zip(BUYER_LINES, clips, strict=True):
        if time.monotonic() - t0 > max_s:
            break
        said = time.monotonic()
        if not await page.evaluate("(b64) => window.demo.say(b64)", base64.b64encode(clip).decode()):
            log.lines.append(LineLog(text, round(said - t0, 1), False, 0.0))
            print(f"  [{said - t0:6.1f}s] page disconnected; stopping the script", flush=True)
            break
        answered = await wait_listening(page, turn_timeout_s + len(clip) / 2 / MIC_RATE, since_active=True)
        log.lines.append(LineLog(text, round(said - t0, 1), answered, round(time.monotonic() - said, 1)))
        print(f"  [{said - t0:6.1f}s] buyer: {text}  -> answered={answered}", flush=True)


async def record(args: argparse.Namespace) -> RunLog:
    log = RunLog(model=args.llm, started=time.strftime("%Y-%m-%d %H:%M:%S"))
    kokoro = await asyncio.to_thread(buyer_voice)
    clips = [await asyncio.to_thread(synthesize, kokoro, line) for line in BUYER_LINES]
    settings = DemoSettings(args.base_url, args.vault, args.llm, record=True)
    server = DemoServer(await load_shared(args.vault, args.ollama_url), settings, args.port)
    runner = await server.start()
    video_dir = OUT_DIR / "demo-video"
    try:
        async with async_playwright() as pw:
            browser = await pw.chromium.launch(args=["--autoplay-policy=no-user-gesture-required"])
            context = await browser.new_context(
                viewport=VIEWPORT,
                record_video_dir=str(video_dir),
                record_video_size={"width": VIEWPORT["width"], "height": VIEWPORT["height"]},
            )
            video_t0 = time.monotonic()  # Playwright's video starts with the page
            page = await context.new_page()
            await page.goto(f"http://127.0.0.1:{args.port}/?mic=script")
            await page.evaluate("() => window.demo.start()")
            t0 = time.monotonic()
            greeted = await wait_listening(page, args.turn_timeout, since_active=True)
            print(f"  greeting done={greeted} after {time.monotonic() - t0:.1f}s", flush=True)
            await play_script(page, clips, log, t0, args.turn_timeout, args.max_seconds)
            final = await page_state(page)
            log.captions, log.frames = final["captions"], final["frames"]
            log.guardrail_blocks = final["guardrail"]
            await page.evaluate("() => document.getElementById('stop').click()")
            for _ in range(CLOSE_WAIT_POLLS):  # the server closes the session when the socket closes
                if not server.busy:
                    break
                await asyncio.sleep(0.1)
            else:
                raise RuntimeError("the demo session did not close; its recording may be incomplete")
            video = page.video
            await context.close()
            await browser.close()
            video_path = Path(await video.path()) if video is not None else None
    finally:
        await runner.cleanup()
    session = server.last_session
    if session is None or session.recorder is None or video_path is None:
        raise RuntimeError("no session was recorded")
    log.turns = [turn_summary(u, r) for u, r in session.turns]
    try:
        audio = await asyncio.to_thread(session.recorder.mix)
        offset_s = max(0.0, session.recorder.t0 - video_t0)
        rate = session.recorder.rate
        log.video_s = await asyncio.to_thread(mux, video_path, audio, rate, offset_s, args.out)
    finally:
        video_path.unlink(missing_ok=True)
    return log


def turn_summary(utterance: str, result: Any) -> dict[str, Any]:
    return {
        "buyer": utterance,
        "speech": list(result.speech),
        "steps": [
            {
                "tool": s.tool,
                "ok": s.result.ok,
                "error_code": s.result.error_code.value if s.result.error_code else None,
            }
            for s in result.steps
        ],
        "llm_calls": result.llm_calls,
        "wall_s": round(result.wall_ms / 1000, 1),
    }


def mux(
    video_path: Path, audio: np.ndarray[Any, np.dtype[np.int16]], rate: int, offset_s: float, out: Path
) -> float:
    """Re-encodes the page video to H.264 and adds the mono audio, delayed by `offset_s`, as AAC.

    Returns the video length in seconds."""
    out.parent.mkdir(parents=True, exist_ok=True)
    pad = np.zeros(int(offset_s * rate), dtype=np.int16)
    samples = np.concatenate([pad, audio])
    with av.open(str(video_path)) as src, av.open(str(out), "w") as dst:
        vin = src.streams.video[0]
        width, height = vin.codec_context.width // 2 * 2, vin.codec_context.height // 2 * 2
        vout = dst.add_stream("libx264", rate=VIDEO_FPS, options={"crf": "26", "preset": "veryfast"})
        vctx = vout.codec_context
        vctx.width, vctx.height, vctx.pix_fmt = width, height, "yuv420p"
        vctx.time_base = Fraction(1, VIDEO_FPS)
        aout = dst.add_stream("aac", rate=rate, layout="mono")
        last_pts = -1
        duration = 0.0
        first: float | None = None
        for frame in src.decode(vin):
            if frame.time is None:
                continue
            first = frame.time if first is None else first
            pts = round((frame.time - first) * VIDEO_FPS)  # the first frame is t=0 of the audio clock too
            if pts <= last_pts:
                continue  # Playwright's WebM has variable timing; keep one frame per output tick
            last_pts = pts
            duration = frame.time - first
            out_frame = frame.reformat(width=width, height=height, format="yuv420p")
            out_frame.pts, out_frame.time_base = pts, Fraction(1, VIDEO_FPS)
            dst.mux(vout.encode(out_frame))
        dst.mux(vout.encode(None))
        resampler = av.AudioResampler(format="fltp", layout="mono", rate=rate)
        end = min(len(samples), int(duration * rate)) if duration else len(samples)
        for start in range(0, end, AUDIO_FRAME):
            chunk = samples[start : min(start + AUDIO_FRAME, end)]
            audio_frame = av.AudioFrame.from_ndarray(chunk.reshape(1, -1), format="s16", layout="mono")
            audio_frame.sample_rate, audio_frame.pts = rate, start
            audio_frame.time_base = Fraction(1, rate)
            for resampled in resampler.resample(audio_frame):
                dst.mux(aout.encode(resampled))
        for resampled in resampler.resample(None):
            dst.mux(aout.encode(resampled))
        dst.mux(aout.encode(None))
    return round(duration, 1)


def parse_args(argv: list[str]) -> argparse.Namespace:
    import os

    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--port", type=int, default=8092)
    p.add_argument("--base-url", default="http://127.0.0.1:4000")
    p.add_argument("--vault", type=Path, default=DEFAULT_VAULT)
    p.add_argument("--llm", default=os.environ.get("LLM_FAST_MODEL", "ollama/qwen3:4b-instruct"))
    p.add_argument("--ollama-url", default=os.environ.get("OLLAMA_BASE_URL", "http://127.0.0.1:11434"))
    p.add_argument("--out", type=Path, default=OUT_DIR / "demo.mp4")
    p.add_argument("--turn-timeout", type=float, default=180.0, help="seconds to wait for each answer")
    p.add_argument("--max-seconds", type=float, default=600.0, help="stop starting new lines after this")
    return p.parse_args(argv)


async def _main(argv: list[str]) -> int:
    args = parse_args(argv)
    log = await record(args)
    run_json = OUT_DIR / "demo-run.json"
    run_json.write_bytes(json.dumps(asdict(log), indent=1, ensure_ascii=False).encode("utf-8"))
    print(f"wrote {args.out} ({log.video_s:.0f} s) and {run_json}")
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
