"""Voice spike agent (task 0.6): a LiveKit Agents worker running the cascaded pipeline.

    uv run python -m demo_agent.spikes.voice_agent dev

It joins every new room on the local LiveKit server. A room named like `vb_<stt>_<model>_<tts>_<lang>_<run>`
(for example `vb_vosk_na_kokoro_hi_r1`) selects that provider combination, so one worker serves the whole
benchmark. Per-turn latency metrics go to the room on data topic `demo.metrics` (numbers only, no text).
"""

from __future__ import annotations

import asyncio
import json
import os
import re
from collections.abc import Mapping
from pathlib import Path
from typing import Any

import structlog
from livekit.agents import AgentServer, JobContext, JobProcess, cli
from livekit.agents.voice.events import ConversationItemAddedEvent
from livekit.plugins import silero

from demo_agent.agent import prompts
from demo_agent.knowledge.map_client import load_map
from demo_agent.providers.llm import build_provider
from demo_agent.voice.pipeline import VoiceConfig, assemble_session, check_pipeline
from demo_agent.voice.turn_taking import turn_taking_for

log = structlog.get_logger(__name__)

METRICS_TOPIC = "demo.metrics"
FIXTURE_MAP = Path(__file__).parent / "fixture_map.json"
ROOM_PATTERN = re.compile(
    r"^vb_(?P<stt>faster_whisper|vosk)_(?P<model>base|small|na)_(?P<tts>piper|kokoro)_(?P<lang>en|hi)_[a-z0-9]{1,16}$"
)
VOICE_NOTE = (
    "\n\nVOICE TEST: there is no screen in this conversation and no tools. Answer from the app summary and "
    "features above, out loud, in one or two short sentences."
)
_METRIC_KEYS = (
    "transcription_delay",
    "end_of_turn_delay",
    "llm_node_ttft",
    "tts_node_ttfb",
    "playback_latency",
    "started_speaking_at",
    "stopped_speaking_at",
)


def room_overrides(room_name: str) -> dict[str, str]:
    """Provider combination encoded in a benchmark room name; any other room uses the env defaults."""
    match = ROOM_PATTERN.fullmatch(room_name)
    if match is None:
        return {}
    out = {"stt_provider": match["stt"], "tts_provider": match["tts"], "default_language": match["lang"]}
    if match["model"] != "na":
        out["stt_model"] = match["model"]
    return out


def metrics_payload(role: str, metrics: Mapping[str, Any]) -> dict[str, Any]:
    """Numbers only: transcripts and replies never leave the worker this way."""
    values = {k: float(metrics[k]) for k in _METRIC_KEYS if isinstance(metrics.get(k), int | float)}
    return {"type": "turn_metrics", "role": role, **values}


def voice_instructions() -> str:
    """The demo system prompt (05-prompts section 1) for the fixture app, plus the voice-test note."""
    product_map = load_map(FIXTURE_MAP, os.environ.get("FIXTURE_BASE_URL", "http://localhost:4000"))
    ctx = prompts.PromptContext(product_map=product_map, tenant_name="Fixture Co", channel="widget")
    return prompts.render_system(ctx) + VOICE_NOTE


def prewarm(proc: JobProcess) -> None:
    turn = turn_taking_for("widget")
    proc.userdata["vad"] = silero.VAD.load(
        min_speech_duration=turn.min_speech_duration_s, min_silence_duration=turn.min_silence_duration_s
    )


server = AgentServer(
    ws_url=os.environ.get("LIVEKIT_URL"),
    api_key=os.environ.get("LIVEKIT_API_KEY"),
    api_secret=os.environ.get("LIVEKIT_API_SECRET"),
)
server.setup_fnc = prewarm


@server.rtc_session()
async def entrypoint(ctx: JobContext) -> None:
    cfg = VoiceConfig.from_env().with_overrides(**room_overrides(ctx.room.name))
    check_pipeline(cfg, os.environ.get("OPENAI_API_KEY", ""))
    built = await assemble_session(
        cfg,
        instructions=voice_instructions(),
        llm_provider=build_provider(os.environ.get("OLLAMA_BASE_URL", "http://localhost:11434")),
        vad_model=ctx.proc.userdata["vad"],
        turn_detection=_turn_detector(),
    )
    state = built.state

    async def publish(payload: dict[str, Any]) -> None:
        await ctx.room.local_participant.publish_data(json.dumps(payload), topic=METRICS_TOPIC)

    def track(task: asyncio.Task[None]) -> None:
        state.tasks.add(task)
        task.add_done_callback(state.tasks.discard)

    @built.session.on("conversation_item_added")
    def _on_item(ev: ConversationItemAddedEvent) -> None:
        role, metrics = getattr(ev.item, "role", None), getattr(ev.item, "metrics", None)
        if role in ("user", "assistant") and metrics:
            track(asyncio.get_running_loop().create_task(publish(metrics_payload(str(role), metrics))))

    state.on_filler = lambda _seconds: track(
        asyncio.get_running_loop().create_task(publish({"type": "filler"}))
    )
    log.info("voice.session_start", stt=cfg.stt_key, tts=cfg.tts_provider, language=cfg.default_language)
    await built.session.start(agent=built.agent, room=ctx.room)


def _turn_detector() -> object | None:
    if os.environ.get("VOICE_TURN_DETECTOR", "model") == "vad":
        return None
    from livekit.plugins.turn_detector.multilingual import MultilingualModel

    return MultilingualModel()


if __name__ == "__main__":
    cli.run_app(server)
