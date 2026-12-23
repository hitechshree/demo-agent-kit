"""Production wiring of the live agent from `WorkerSettings` (main.py builds it once per process).

Local mode (ADR 0002, ADR 0005): Ollama models, Ollama embeddings, Vosk/Whisper STT and Piper/Kokoro TTS
from `VOICE_MODELS_DIR`, Silero VAD and the LiveKit multilingual turn detector in-process. Knowledge search
calls Core.Api with the session's worker JWT (knowledge/rag_client.py).
"""

from __future__ import annotations

import asyncio
from pathlib import Path
from typing import Any

import httpx
import structlog

from demo_agent.config import WorkerSettings
from demo_agent.contracts.models import SessionChannel
from demo_agent.knowledge.rag_client import HttpRagClient
from demo_agent.providers.embeddings import (
    EmbeddingProvider,
    OllamaEmbeddings,
    OpenAICompatEmbeddings,
    SarvamEmbeddings,
)
from demo_agent.providers.llm import build_provider_from_settings, split_model_id
from demo_agent.session.brain import BrainSettings, RagKnowledge
from demo_agent.session.live import AgentStarter, RoomDataLink, SessionSignals
from demo_agent.session.live_agent import (
    AgentSetup,
    LiveAgent,
    LiveSettings,
    Providers,
    StartableVoice,
    start_live_agent,
)
from demo_agent.session.recovery import IdleTracker
from demo_agent.telemetry.metrics import worker_metrics
from demo_agent.telemetry.turn_timing import TurnSpans
from demo_agent.voice.livekit_voice import LiveKitVoice, VoiceListener
from demo_agent.voice.pipeline import (
    VoiceConfig,
    build_stt_engine,
    build_tts_engine,
    stt_language,
    with_persona_voices,
)
from demo_agent.voice.stt.base import LocalSTT
from demo_agent.voice.tts.base import LocalTTS
from demo_agent.voice.turn_taking import Channel, turn_taking_for

log = structlog.get_logger(__name__)

WARM_TIMEOUT_S = 10.0


def brain_settings(settings: WorkerSettings) -> BrainSettings:
    return BrainSettings(
        fast_model=settings.llm_fast_model,
        strong_model=settings.llm_strong_model,
        fallback_models=settings.fallback_models,
        max_steps=settings.max_tool_steps,
        action_nudge=settings.action_nudge,
        playbook_threshold=settings.playbook_match_threshold,
        stream_idle_timeout_s=settings.llm_stream_idle_timeout_s,
    )


def voice_config(settings: WorkerSettings, channel: Channel = "widget") -> VoiceConfig:
    languages = settings.voice_language_list
    return VoiceConfig(
        pipeline=settings.voice_pipeline,
        stt_provider=settings.stt_provider,
        stt_model=settings.stt_model,
        tts_provider=settings.tts_provider,
        llm_model=settings.llm_fast_model,
        languages=languages,
        default_language=languages[0],
        channel=channel,
        preemptive=False,  # replies come from the agent loop, not LiveKit's LLM node
        models_root=Path(settings.voice_models_dir) if settings.voice_models_dir else None,
    )


def embedder(settings: WorkerSettings, http: httpx.AsyncClient) -> EmbeddingProvider | None:
    provider, model = split_model_id(settings.embedding_model)
    if provider == "ollama":
        return OllamaEmbeddings(settings.ollama_base_url, model, http)
    if provider == "openai" and settings.openai_api_key.get_secret_value():
        return OpenAICompatEmbeddings(
            "https://api.openai.com/v1", model, settings.openai_api_key.get_secret_value(), http
        )
    if provider == "sarvam" and settings.sarvam_api_key.get_secret_value():  # ADR 0036
        return SarvamEmbeddings(
            settings.sarvam_api_key.get_secret_value(),
            model,
            base_url=settings.sarvam_base_url,
            expected_dim=settings.embedding_dim,
            client=http,
        )
    log.warning("embeddings.unavailable", provider=provider)  # playbooks fall back to free-form turns
    return None


def _channel(channel: SessionChannel) -> Channel:
    value = channel.value
    return "meeting" if value == "meeting" else "link" if value == "link" else "widget"


class VoiceModels:  # pragma: no cover - loads local model files; covered by the voice integration tests
    """Process-wide VAD and turn detector, loaded once in `warming`."""

    def __init__(self, settings: WorkerSettings) -> None:
        self._settings = settings
        self._vad: dict[str, Any] = {}
        self._detector: Any = None

    async def warm(self) -> None:
        """Bounded: the worker's warm budget is 15 s; whatever is not loaded yet loads at session start."""
        try:
            await asyncio.wait_for(self._load(), WARM_TIMEOUT_S)
        except TimeoutError:
            log.warning("voice.warm_timeout", timeout_s=WARM_TIMEOUT_S)

    async def _load(self) -> None:
        cfg = voice_config(self._settings)
        await asyncio.to_thread(build_stt_engine, cfg)
        await asyncio.to_thread(build_tts_engine, cfg)
        for channel in ("widget", "meeting"):
            await asyncio.to_thread(self.vad, channel)
        if self._settings.voice_turn_detector == "model":
            from demo_agent.voice.loopback import InProcessInference, local_turn_detector

            executor = InProcessInference()
            await executor.warm()
            self._detector = local_turn_detector(executor)

    def vad(self, channel: Channel) -> Any:
        key = "meeting" if channel == "meeting" else "widget"
        if key not in self._vad:
            from livekit.plugins import silero

            turn = turn_taking_for(channel)
            self._vad[key] = silero.VAD.load(
                min_speech_duration=turn.min_speech_duration_s,
                min_silence_duration=turn.min_silence_duration_s,
            )
        return self._vad[key]

    @property
    def detector(self) -> Any:
        return self._detector


def agent_starter(
    settings: WorkerSettings, http: httpx.AsyncClient, models: VoiceModels
) -> AgentStarter:  # pragma: no cover - production wiring (real providers and a LiveKit room)
    llm = build_provider_from_settings(settings)  # ollama, openai, sarvam and compat ids (ADR 0036)
    embed = embedder(settings, http)
    metrics = worker_metrics()
    spans = TurnSpans()

    async def start(setup: AgentSetup, room: object, signals: SessionSignals, idle: IdleTracker) -> LiveAgent:
        from livekit import rtc

        channel = _channel(setup.assignment.channel)
        persona = setup.context.persona
        cfg = with_persona_voices(voice_config(settings, channel), persona.voice, persona.default_language)
        token = setup.assignment.worker_token or ""

        async def voice(listener: VoiceListener) -> StartableVoice:
            stt = LocalSTT(await asyncio.to_thread(build_stt_engine, cfg), language=stt_language(cfg))
            tts = LocalTTS(await asyncio.to_thread(build_tts_engine, cfg), language=cfg.default_language)
            return LiveKitVoice(
                stt_engine=stt,
                tts_engine=tts,
                vad_model=models.vad(channel),
                turn=turn_taking_for(channel),
                turn_detection=models.detector,
                listener=listener,
                metrics=metrics,
                room=room if isinstance(room, rtc.Room) else None,
            )

        return await start_live_agent(
            setup,
            LiveSettings(
                brain=brain_settings(settings),
                voice_languages=cfg.languages,
                filler_after_s=settings.filler_delay_ms / 1000,
            ),
            Providers(
                llm=llm,
                embedder=embed,
                knowledge=RagKnowledge(HttpRagClient(http, settings.core_api_url, token)) if token else None,
                voice=voice,
                metrics=metrics,
                spans=spans,
            ),
            data=RoomDataLink(room),
            idle=idle,
            request_end=signals.request_end,
        )

    return start
