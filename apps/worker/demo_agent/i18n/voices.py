"""Per-language TTS voice per persona (ADR 0039).

`core.personas.voice` (jsonb) is `{"provider", "voice_id", "speed", "voices": {"<lang>": "<voice id>"}}`.
`voices` is optional: the admin console persona editor sets one voice per persona language. Resolution for a
language: the persona's `voices[lang]`, else its `voice_id` for the default language, else the catalog's local
Piper voice for that language (Piper only), else None (the provider's default voice).
"""

from __future__ import annotations

import re

from pydantic import BaseModel, ConfigDict, Field, field_validator

from demo_agent.i18n.languages import get
from demo_agent.voice.language import base_language

PIPER = "piper"
# Voice ids name model files (Piper) or vendor voices: no path separators, no "..". Same rule in Core.Api.
VOICE_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$")


def is_safe_voice_id(voice: str) -> bool:
    return bool(VOICE_ID.fullmatch(voice)) and ".." not in voice


class PersonaVoice(BaseModel):
    model_config = ConfigDict(frozen=True, extra="ignore")

    provider: str = PIPER
    voice_id: str | None = None
    speed: float = Field(default=1.0, gt=0, le=3)
    voices: dict[str, str] = Field(default_factory=dict)

    @field_validator("voices")
    @classmethod
    def _voices(cls, value: dict[str, str]) -> dict[str, str]:
        """Keys as base language codes; unsafe or empty ids are dropped (the default voice is used instead)."""
        return {
            base_language(lang): voice.strip()
            for lang, voice in value.items()
            if base_language(lang) and is_safe_voice_id(voice.strip())
        }

    @field_validator("voice_id")
    @classmethod
    def _voice_id(cls, value: str | None) -> str | None:
        return value if value is not None and is_safe_voice_id(value) else None

    def voice_for(self, language: str, default_language: str = "en") -> str | None:
        lang = base_language(language)
        if lang in self.voices:
            return self.voices[lang]
        if lang == base_language(default_language) and self.voice_id:
            return self.voice_id
        entry = get(lang)
        if self.provider == PIPER and entry is not None:
            return entry.piper_voice
        return None

    def voices_for(self, languages: tuple[str, ...], default_language: str = "en") -> dict[str, str]:
        """Language -> voice id for the languages that have one (input to the TTS engine)."""
        out: dict[str, str] = {}
        for language in languages:
            voice = self.voice_for(language, default_language)
            if voice is not None:
                out[base_language(language)] = voice
        return out
