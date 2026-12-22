"""Voice pipeline selection: one interface for Pipeline A (cascaded) and B (realtime).

Providers are chosen by env var (STT_PROVIDER, STT_MODEL, TTS_PROVIDER, VOICE_PIPELINE); local engines are
first-class providers (constraint C3). Engines are loaded once per process and cached.
"""

from __future__ import annotations

import asyncio
import os
import threading
from collections.abc import Callable, Mapping
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any, Literal, cast

from livekit.agents import AgentSession, llm, vad

from demo_agent.i18n.voices import PIPER, PersonaVoice, is_safe_voice_id
from demo_agent.providers.llm import LlmProvider
from demo_agent.voice.cascaded import DemoVoiceAgent, VoiceState, build_session, wire_session
from demo_agent.voice.fillers import FillerCache
from demo_agent.voice.language import LanguageTracker
from demo_agent.voice.llm_bridge import ProviderLLM
from demo_agent.voice.models import models_dir, whisper_dir
from demo_agent.voice.realtime import require_realtime_key
from demo_agent.voice.stt.base import LocalSTT, SttEngine
from demo_agent.voice.tts.base import LocalTTS, TtsEngine
from demo_agent.voice.turn_taking import Channel, turn_taking_for

PipelineKind = Literal["cascaded", "realtime"]
STT_PROVIDERS = ("faster_whisper", "vosk", "fake", "sarvam")  # sarvam: ADR 0036
WHISPER_MODELS = ("base", "small")
TTS_PROVIDERS = ("piper", "kokoro", "fake", "sarvam")
SUPPORTED_LANGUAGES = ("en", "hi")
CHANNELS: tuple[Channel, ...] = ("widget", "link", "meeting")


class VoiceConfigError(ValueError):
    pass


@dataclass(frozen=True)
class VoiceConfig:
    pipeline: PipelineKind = "cascaded"
    stt_provider: str = "faster_whisper"
    stt_model: str = "small"
    tts_provider: str = "piper"
    llm_model: str = "ollama/qwen3:4b-instruct"
    languages: tuple[str, ...] = SUPPORTED_LANGUAGES
    default_language: str = "en"
    channel: Channel = "widget"
    preemptive: bool = True
    models_root: Path | None = None
    # (language, Piper voice name) from the persona (i18n/voices.py); overrides PIPER_VOICES (ADR 0039).
    tts_voices: tuple[tuple[str, str], ...] = ()

    def __post_init__(self) -> None:
        if self.pipeline not in ("cascaded", "realtime"):
            raise VoiceConfigError(f"unknown VOICE_PIPELINE {self.pipeline!r}")
        if self.stt_provider not in STT_PROVIDERS:
            raise VoiceConfigError(f"unknown STT_PROVIDER {self.stt_provider!r}")
        if self.stt_provider == "faster_whisper" and self.stt_model not in WHISPER_MODELS:
            raise VoiceConfigError(f"unknown STT_MODEL {self.stt_model!r}")
        if self.tts_provider not in TTS_PROVIDERS:
            raise VoiceConfigError(f"unknown TTS_PROVIDER {self.tts_provider!r}")
        if not self.languages or any(lang not in SUPPORTED_LANGUAGES for lang in self.languages):
            raise VoiceConfigError(f"VOICE_LANGUAGES must be a subset of {SUPPORTED_LANGUAGES}")
        if self.default_language not in self.languages:
            raise VoiceConfigError("default language must be one of VOICE_LANGUAGES")
        if self.channel not in CHANNELS:
            raise VoiceConfigError(f"unknown channel {self.channel!r}")

    @property
    def root(self) -> Path:
        return self.models_root or models_dir()

    @property
    def stt_key(self) -> str:
        return (
            f"{self.stt_provider}/{self.stt_model}"
            if self.stt_provider == "faster_whisper"
            else self.stt_provider
        )

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> VoiceConfig:
        e = os.environ if env is None else env
        languages = tuple(s.strip() for s in (e.get("VOICE_LANGUAGES") or "en,hi").split(",") if s.strip())
        return cls(
            pipeline=cast(PipelineKind, e.get("VOICE_PIPELINE", "cascaded")),  # validated in __post_init__
            stt_provider=e.get("STT_PROVIDER", "faster_whisper"),
            stt_model=e.get("STT_MODEL", "small"),
            tts_provider=e.get("TTS_PROVIDER", "piper"),
            llm_model=e.get("LLM_FAST_MODEL", "ollama/qwen3:4b-instruct"),
            languages=languages,
            default_language=languages[0] if languages else "en",
            preemptive=e.get("VOICE_PREEMPTIVE", "1") != "0",
            models_root=Path(e["VOICE_MODELS_DIR"]) if e.get("VOICE_MODELS_DIR") else None,
        )

    def with_overrides(self, **changes: str) -> VoiceConfig:
        return replace(self, **changes)  # type: ignore[arg-type]  # values validated in __post_init__


def check_pipeline(cfg: VoiceConfig, realtime_key: str = "") -> None:
    """Pipeline B needs a paid realtime model; refuse clearly in keyless mode."""
    if cfg.pipeline == "realtime":
        require_realtime_key("openai", realtime_key)


_cache: dict[tuple[str, ...], object] = {}
_cache_lock = threading.Lock()


def _cached[T](key: tuple[str, ...], factory: Callable[[], T]) -> T:
    """Engines load once per process (models take seconds to load and hundreds of MB)."""
    with _cache_lock:
        if key not in _cache:
            _cache[key] = factory()
        return cast(T, _cache[key])


def build_stt_engine(cfg: VoiceConfig) -> SttEngine:
    root = cfg.root

    def make() -> SttEngine:
        if cfg.stt_provider == "faster_whisper":
            from demo_agent.voice.stt.faster_whisper import FasterWhisperEngine

            return FasterWhisperEngine(whisper_dir(cfg.stt_model, root), cfg.stt_model)
        if cfg.stt_provider == "vosk":
            from demo_agent.voice.stt.vosk import VoskEngine

            dirs = {lang: root / "vosk" / VOSK_MODELS[lang] for lang in cfg.languages}
            return VoskEngine(dirs, cfg.default_language)
        if cfg.stt_provider == "sarvam":
            from demo_agent.voice.sarvam_factory import sarvam_stt_engine

            return sarvam_stt_engine()
        from demo_agent.voice.stt.fake import FakeSttEngine

        return FakeSttEngine(script=[])

    return _cached(("stt", cfg.stt_key, str(root), ",".join(cfg.languages)), make)


VOSK_MODELS = {"en": "vosk-model-small-en-us-0.15", "hi": "vosk-model-small-hi-0.22"}
PIPER_VOICES = {"en": "en_US-lessac-medium.onnx", "hi": "hi_IN-pratham-medium.onnx"}


def build_tts_engine(cfg: VoiceConfig) -> TtsEngine:
    root = cfg.root

    def make() -> TtsEngine:
        if cfg.tts_provider == "piper":
            from demo_agent.voice.tts.piper import PiperEngine

            return PiperEngine({lang: root / "piper" / piper_voice_file(cfg, lang) for lang in cfg.languages})
        if cfg.tts_provider == "kokoro":
            from demo_agent.voice.tts.kokoro import KokoroEngine

            return KokoroEngine(
                root / "kokoro" / "kokoro-v1.0.int8.onnx", root / "kokoro" / "voices-v1.0.bin"
            )
        if cfg.tts_provider == "sarvam":
            from demo_agent.voice.sarvam_factory import sarvam_tts_engine

            return sarvam_tts_engine(root, cfg.languages)
        from demo_agent.voice.tts.fake import FakeTtsEngine

        return FakeTtsEngine()

    voices = ",".join(f"{lang}={voice}" for lang, voice in cfg.tts_voices)
    return _cached(("tts", cfg.tts_provider, str(root), ",".join(cfg.languages), voices), make)


def piper_voice_file(cfg: VoiceConfig, lang: str) -> str:
    """The persona's voice for `lang` when set, else the default local voice."""
    chosen = dict(cfg.tts_voices).get(lang)
    if chosen is None:
        return PIPER_VOICES[lang]
    if not is_safe_voice_id(chosen):
        raise VoiceConfigError(f"invalid voice id for {lang!r}")
    return chosen if chosen.endswith(".onnx") else f"{chosen}.onnx"


def with_persona_voices(cfg: VoiceConfig, voice: PersonaVoice, default_language: str = "en") -> VoiceConfig:
    """The persona's per-language Piper voices (ADR 0039) for this session.

    Only voices whose model file is installed are used, so a missing file falls back to the default voice
    instead of failing the voice pipeline. Other TTS providers keep their configured default speaker.
    """
    if cfg.tts_provider != "piper" or voice.provider != PIPER:
        return cfg
    chosen: list[tuple[str, str]] = []
    for lang in cfg.languages:
        name = voice.voice_for(lang, default_language)
        if name is None:
            continue
        file = name if name.endswith(".onnx") else f"{name}.onnx"
        if file != PIPER_VOICES.get(lang) and (cfg.root / "piper" / file).is_file():
            chosen.append((lang, name))
    return replace(cfg, tts_voices=tuple(chosen))


@dataclass(frozen=True)
class AssembledSession:
    session: AgentSession[None]
    agent: DemoVoiceAgent
    state: VoiceState
    stt: LocalSTT
    tts: LocalTTS


async def assemble_session(
    cfg: VoiceConfig,
    *,
    instructions: str,
    llm_provider: LlmProvider,
    vad_model: vad.VAD,
    turn_detection: object | None,
    aec_warmup: bool = True,
    llm_engine: llm.LLM[Any] | None = None,
) -> AssembledSession:
    """Everything the cascaded pipeline needs for one session; the caller attaches I/O and starts it.

    `llm_engine` replaces the plain reply LLM, e.g. with the browser agent loop (voice/agent_bridge.py)."""
    turn = turn_taking_for(cfg.channel)
    # Model loads take seconds: keep them off the event loop.
    stt_engine = LocalSTT(await asyncio.to_thread(build_stt_engine, cfg), language=stt_language(cfg))
    tts_engine = LocalTTS(await asyncio.to_thread(build_tts_engine, cfg), language=cfg.default_language)
    tracker = LanguageTracker(cfg.languages, cfg.default_language)
    state = VoiceState(
        language=tracker.initial(),
        tracker=tracker,
        base_instructions=instructions,
        fillers=await FillerCache.build(cfg.languages, tts_engine.synthesize_pcm),
    )
    agent = DemoVoiceAgent(instructions, state, turn, tts_engine)  # llm_node adds the reply language
    session = build_session(
        stt_engine=stt_engine,
        llm_engine=llm_engine or ProviderLLM(llm_provider, cfg.llm_model),
        tts_engine=tts_engine,
        vad_model=vad_model,
        turn=turn,
        turn_detection=turn_detection,
        preemptive=cfg.preemptive,
        aec_warmup=aec_warmup,
    )
    wire_session(session, agent, state, stt_engine, tts_engine)
    return AssembledSession(session, agent, state, stt_engine, tts_engine)


def stt_language(cfg: VoiceConfig) -> str | None:
    """Whisper auto-detects (needed for language switching); Vosk has one model per language."""
    return None if cfg.stt_provider in ("faster_whisper", "sarvam") else cfg.default_language
