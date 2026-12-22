"""Meeting disclosure (04-worker.md section 12.4): chat text on join, one spoken sentence soon after.

The chat text is the persona's `disclosure_text[lang]` when the tenant set one, else the localised default
from `meeting/lines/<lang>.yaml` (`i18n/lines/<lang>.yaml` for the languages without a meeting file).
`MeetingMode` posts it once on `in_call` and speaks the one-sentence version once, after the host's first
utterance or `SPEAK_AFTER_S`, whichever comes first.
"""

from __future__ import annotations

from collections.abc import Mapping

from demo_agent.i18n import lines as i18n_lines
from demo_agent.meeting import lines as lines_mod

SPEAK_AFTER_S = 10.0
MAX_CHAT_CHARS = 500


def disclosure_text(
    name: str,
    tenant: str,
    product: str,
    recorded: bool,
    language: str = lines_mod.DEFAULT_LANGUAGE,
    persona_texts: Mapping[str, str] | None = None,
) -> str:
    custom = _persona_text(persona_texts, language)
    if custom:
        return custom[:MAX_CHAT_CHARS]
    if not lines_mod.has_own_lines(language):  # the other supported languages (ADR 0039)
        return i18n_lines.lines_for(language).chat_disclosure(
            name=name, tenant=tenant, product=product, recorded=recorded
        )[:MAX_CHAT_CHARS]
    d = lines_mod.load(language).disclosure
    recording = d.chat_recording if recorded else ""
    return d.chat.format(name=name, tenant=tenant, product=product, recording=recording)


def spoken_disclosure(
    name: str, tenant: str, recorded: bool, language: str = lines_mod.DEFAULT_LANGUAGE
) -> str:
    if not lines_mod.has_own_lines(language):
        return i18n_lines.lines_for(language).spoken_disclosure(
            name=name, tenant=tenant, product="", recorded=recorded
        )
    d = lines_mod.load(language).disclosure
    what = d.spoken_recorded if recorded else d.spoken_transcribed
    return d.spoken.format(name=name, tenant=tenant, what=what)


def _persona_text(texts: Mapping[str, str] | None, language: str) -> str:
    if not texts:
        return ""
    code = language.split("-")[0].lower()
    for key in (language, code):
        value = texts.get(key)
        if isinstance(value, str) and value.strip():
            return value.strip()
    return ""
