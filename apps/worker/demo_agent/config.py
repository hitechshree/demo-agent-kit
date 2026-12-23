"""Worker settings: every worker env var from docs/build/07-infra-config.md section 2."""

from __future__ import annotations

from pathlib import Path
from typing import Literal

from pydantic import Field, SecretStr, field_validator
from pydantic_settings import BaseSettings, SettingsConfigDict


class WorkerSettings(BaseSettings):
    """Loaded from the environment (and `.env` when present). Secrets are `SecretStr` so they never print."""

    model_config = SettingsConfigDict(env_file=".env", extra="ignore", frozen=True)

    environment: str = "local"
    region: str = "in"
    log_level: str = "info"
    otel_exporter_otlp_endpoint: str = "http://otel-collector:4317"
    redis_url: str = "redis://redis:6379/0"
    rabbitmq_url: SecretStr = SecretStr("amqp://guest:guest@rabbitmq:5672/")
    secret_store_kind: Literal["file", "azure_kv", "aws_sm"] = "file"  # noqa: S105 - store kind, not a secret
    secret_store_path: Path = Path("/run/secrets/dev-vault.json")
    livekit_url: str = "ws://livekit:7880"
    livekit_api_key: SecretStr = SecretStr("")
    livekit_api_secret: SecretStr = SecretStr("")
    public_base_url: str = "http://localhost:8080"
    core_api_url: str = "http://core-api:8080"
    object_store_endpoint: str = ""
    object_store_key: SecretStr = SecretStr("")
    object_store_secret: SecretStr = SecretStr("")
    object_store_path: Path = Path("/data/objects")
    build_sha: str = "dev"
    # Egress (ADR 0044): the browser's proxy (required outside local/dev/test) and the private-address guard
    # (None = on outside local/dev/test).
    egress_proxy_url: str = ""
    browser_block_private_networks: bool | None = None

    worker_id: str = ""
    mode: Literal["session", "explore"] = "session"
    explore_job_file: Path | None = (
        None  # set: run that one job file (ADR 0031); unset: explore pool (ADR 0043)
    )
    explore_out_dir: Path = Path("/data/explore")
    explore_use_llm: bool = True
    worker_state_key: SecretStr = SecretStr("")
    llm_fast_model: str = "ollama/qwen3:4b-instruct"  # local-mode defaults: ADR 0005
    llm_strong_model: str = "ollama/qwen3:4b-instruct"
    llm_classifier_model: str = "ollama/qwen3:1.7b"
    llm_fallback_models: str = "ollama/qwen3:1.7b"
    ollama_base_url: str = "http://127.0.0.1:11434"
    openai_api_key: SecretStr = SecretStr("")
    google_api_key: SecretStr = SecretStr("")
    anthropic_api_key: SecretStr = SecretStr("")
    azure_openai_endpoint: str = ""
    azure_openai_api_key: SecretStr = SecretStr("")
    # ADR 0036: Sarvam AI (LLM `sarvam/<model>`, STT/TTS provider `sarvam`, embeddings `sarvam/<model>`).
    sarvam_api_key: SecretStr = SecretStr("")
    sarvam_stt_mode: Literal["rest", "realtime"] = "rest"
    sarvam_tts_speaker: str = ""
    sarvam_base_url: str = "https://api.sarvam.ai"  # shared with the control plane (ADR 0037)
    # ADR 0036: any OpenAI-compatible endpoint as `compat/<model>` (Groq, OpenRouter, Gemini OpenAI endpoint).
    llm_openai_base_url: str = ""
    llm_openai_api_key: SecretStr = SecretStr("")
    embedding_model: str = "ollama/bge-m3"
    embedding_dim: int = 1024
    stt_provider: str = "faster_whisper"
    stt_api_key: SecretStr = SecretStr("")
    stt_model: str = "small"
    tts_provider: str = "piper"
    tts_api_key: SecretStr = SecretStr("")
    voice_pipeline: Literal["cascaded", "realtime"] = "cascaded"
    voice_languages: str = "en,hi"
    voice_turn_detector: Literal["model", "vad"] = "model"
    voice_models_dir: str = ""
    max_tool_steps: int = Field(default=8, ge=1, le=20)
    action_nudge: bool = True
    playbook_match_threshold: float = Field(default=0.82, ge=0, le=1)
    screenshot_max_width: int = 1280
    screenshot_jpeg_quality: int = Field(default=70, ge=10, le=100)
    video_fps_widget: int = 20
    video_fps_meeting: int = 15
    filler_delay_ms: int = 900
    idle_prompt_s: int = 60
    idle_end_s: int = 180
    addressed_confidence_min: float = 0.7
    live_tests: bool = False
    prices_file: Path = Path("/app/config/prices.yaml")

    @field_validator("explore_job_file", mode="before")
    @classmethod
    def _empty_job_file_is_none(cls, value: object) -> object:
        return None if value in ("", None) else value

    @property
    def block_private_networks(self) -> bool:
        if self.browser_block_private_networks is not None:
            return self.browser_block_private_networks
        return self.environment not in ("local", "dev", "test")

    @property
    def voice_language_list(self) -> tuple[str, ...]:
        return tuple(s.strip() for s in self.voice_languages.split(",") if s.strip()) or ("en",)

    @property
    def fallback_models(self) -> tuple[str, ...]:
        return tuple(m.strip() for m in self.llm_fallback_models.split(",") if m.strip())
