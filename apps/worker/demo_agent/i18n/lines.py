"""Localised fixed lines per language: `i18n/lines/<lang>.yaml` (ADR 0039).

Schema (shared with the meeting-mode commands of task 2.3):

    will_confirm: str                 hard rule 8 line (05-prompts.md)
    fillers: [str, ...]               short pre-generated fillers (04-worker.md section 10)
    disclosure_chat: str | {transcribed: str, recorded: str}     meeting chat disclosure (section 12.4)
    disclosure_spoken: str | {transcribed: str, recorded: str}   one spoken sentence
    commands: {pause: [...], resume: [...], stop_recording: [...], leave: [...]}   (section 12.3)
    command_fillers: [str, ...]       optional: polite words allowed around a command ("please")
    claim_words: {money: [...], percent: [...], offer: [...]}   optional: speech-filter claim words

Disclosure templates use `{name}`, `{tenant}` and `{product}`. Every non-English file is a draft machine
translation until a native speaker reviews it (listed in ADR 0039).
"""

from __future__ import annotations

import unicodedata
from functools import cache
from pathlib import Path
from typing import Any

import yaml
from pydantic import BaseModel, ConfigDict, Field, field_validator

from demo_agent.i18n.languages import DEFAULT_LANGUAGE, SUPPORTED_CODES, get

LINES_DIR = Path(__file__).parent / "lines"
REQUIRED_KEYS = ("will_confirm", "fillers", "disclosure_chat", "disclosure_spoken", "commands")
COMMAND_KINDS = ("pause", "resume", "stop_recording", "leave")
DISCLOSURE_FIELDS = frozenset({"name", "tenant", "product"})


class _Frozen(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class Disclosure(_Frozen):
    transcribed: str = Field(min_length=1)
    recorded: str = Field(min_length=1)

    @classmethod
    def parse(cls, value: Any) -> Disclosure:
        """A plain string is used whether or not the call is recorded."""
        if isinstance(value, str):
            return cls(transcribed=value, recorded=value)
        return cls.model_validate(value)

    def text(self, recorded: bool, **fields: str) -> str:
        return (self.recorded if recorded else self.transcribed).format(**fields)


class Commands(_Frozen):
    pause: tuple[str, ...] = Field(min_length=1)
    resume: tuple[str, ...] = Field(min_length=1)
    stop_recording: tuple[str, ...] = Field(min_length=1)
    leave: tuple[str, ...] = Field(min_length=1)

    def phrases(self, kind: str) -> tuple[str, ...]:
        value: tuple[str, ...] = getattr(self, kind)
        return value


class ClaimWords(_Frozen):
    money: tuple[str, ...] = ()
    percent: tuple[str, ...] = ()
    offer: tuple[str, ...] = ()


class Lines(_Frozen):
    language: str
    will_confirm: str = Field(min_length=1)
    fillers: tuple[str, ...] = Field(min_length=2)
    disclosure_chat: Disclosure
    disclosure_spoken: Disclosure
    commands: Commands
    command_fillers: tuple[str, ...] = ()
    claim_words: ClaimWords = ClaimWords()

    @field_validator("disclosure_chat", "disclosure_spoken", mode="before")
    @classmethod
    def _disclosure(cls, value: Any) -> Disclosure:
        return value if isinstance(value, Disclosure) else Disclosure.parse(value)

    def chat_disclosure(self, *, name: str, tenant: str, product: str, recorded: bool) -> str:
        return self.disclosure_chat.text(recorded, name=name, tenant=tenant, product=product)

    def spoken_disclosure(self, *, name: str, tenant: str, product: str, recorded: bool) -> str:
        return self.disclosure_spoken.text(recorded, name=name, tenant=tenant, product=product)


class LinesError(ValueError):
    pass


def nfc(value: Any) -> Any:
    """NFC-normalise every string, so lines compare equal to NFC-normalised transcripts."""
    if isinstance(value, str):
        return unicodedata.normalize("NFC", value)
    if isinstance(value, dict):
        return {k: nfc(v) for k, v in value.items()}
    if isinstance(value, list):
        return [nfc(v) for v in value]
    return value


def parse_lines(raw: Any, source: str) -> Lines:
    raw = nfc(raw)
    if not isinstance(raw, dict):
        raise LinesError(f"{source}: expected a mapping")
    missing = [key for key in REQUIRED_KEYS if key not in raw]
    if missing:
        raise LinesError(f"{source}: missing keys {', '.join(missing)}")
    try:
        return Lines.model_validate(raw)
    except ValueError as exc:
        raise LinesError(f"{source}: {exc}") from None


@cache
def load_lines(code: str) -> Lines:
    """Lines for a supported base language code (KeyError for an unsupported one)."""
    if code not in SUPPORTED_CODES:
        raise KeyError(code)
    path = LINES_DIR / f"{code}.yaml"
    lines = parse_lines(yaml.safe_load(path.read_text(encoding="utf-8")), path.name)
    if lines.language != code:
        raise LinesError(f"{path.name}: language is {lines.language!r}")
    return lines


def lines_for(tag: str | None) -> Lines:
    """Lines for `hi`, `hi-IN`, ...; English for an unknown or unsupported language."""
    lang = get(tag)
    return load_lines(lang.code if lang is not None else DEFAULT_LANGUAGE)


def will_confirm_line(tag: str | None) -> str:
    return lines_for(tag).will_confirm


def filler_texts() -> dict[str, tuple[str, ...]]:
    return {code: load_lines(code).fillers for code in SUPPORTED_CODES}
