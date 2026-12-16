"""The 26 supported languages (ADR 0039).

No list of 26 exists in the build docs, so the set is: English, the 22 scheduled languages of India (Hindi
included) and Arabic, German and Spanish (the foreign languages already in the eval plan, 08-testing-evals.md).

`whisper_stt`: faster-whisper can transcribe it (local STT). `piper_voice`: default local Piper voice, or None
when no local voice exists (a cloud TTS provider and a persona voice are then needed for speech; text chat
works in every language).
"""

from __future__ import annotations

from dataclasses import dataclass

from demo_agent.voice.language import base_language

DEFAULT_LANGUAGE = "en"


@dataclass(frozen=True)
class Language:
    code: str  # BCP-47 base tag, as stored in personas.languages
    name: str  # English name, used in prompts ("Reply in Hindi")
    native_name: str
    script: str  # ISO 15924
    whisper_stt: bool = True
    piper_voice: str | None = None
    rtl: bool = False


LANGUAGES: tuple[Language, ...] = (
    Language("en", "English", "English", "Latn", piper_voice="en_US-lessac-medium"),
    Language("hi", "Hindi", "हिन्दी", "Deva", piper_voice="hi_IN-pratham-medium"),
    Language("as", "Assamese", "অসমীয়া", "Beng"),
    Language("bn", "Bengali", "বাংলা", "Beng"),
    Language("brx", "Bodo", "बड़ो", "Deva", whisper_stt=False),
    Language("doi", "Dogri", "डोगरी", "Deva", whisper_stt=False),
    Language("gu", "Gujarati", "ગુજરાતી", "Gujr"),
    Language("kn", "Kannada", "ಕನ್ನಡ", "Knda"),
    Language("ks", "Kashmiri", "کٲشُر", "Arab", whisper_stt=False, rtl=True),
    Language("kok", "Konkani", "कोंकणी", "Deva", whisper_stt=False),
    Language("mai", "Maithili", "मैथिली", "Deva", whisper_stt=False),
    Language("ml", "Malayalam", "മലയാളം", "Mlym"),
    Language("mni", "Manipuri", "ꯃꯤꯇꯩꯂꯣꯟ", "Mtei", whisper_stt=False),
    Language("mr", "Marathi", "मराठी", "Deva"),
    Language("ne", "Nepali", "नेपाली", "Deva", piper_voice="ne_NP-google-medium"),
    Language("or", "Odia", "ଓଡ଼ିଆ", "Orya", whisper_stt=False),
    Language("pa", "Punjabi", "ਪੰਜਾਬੀ", "Guru"),
    Language("sa", "Sanskrit", "संस्कृतम्", "Deva"),
    Language("sat", "Santali", "ᱥᱟᱱᱛᱟᱲᱤ", "Olck", whisper_stt=False),
    Language("sd", "Sindhi", "سنڌي", "Arab", rtl=True),
    Language("ta", "Tamil", "தமிழ்", "Taml"),
    Language("te", "Telugu", "తెలుగు", "Telu"),
    Language("ur", "Urdu", "اردو", "Arab", rtl=True),
    Language("ar", "Arabic", "العربية", "Arab", piper_voice="ar_JO-kareem-medium", rtl=True),
    Language("de", "German", "Deutsch", "Latn", piper_voice="de_DE-thorsten-medium"),
    Language("es", "Spanish", "Español", "Latn", piper_voice="es_ES-davefx-medium"),
)
BY_CODE: dict[str, Language] = {lang.code: lang for lang in LANGUAGES}
SUPPORTED_CODES: tuple[str, ...] = tuple(BY_CODE)


def get(tag: str | None) -> Language | None:
    """The catalog entry for `hi`, `hi-IN` or `HI_in`; None when unsupported."""
    return BY_CODE.get(base_language(tag))


def is_supported(tag: str | None) -> bool:
    return get(tag) is not None


def language_name(tag: str | None) -> str:
    """English name for prompts; an unsupported tag is returned as given (never an empty string)."""
    lang = get(tag)
    return lang.name if lang is not None else (tag or BY_CODE[DEFAULT_LANGUAGE].name)


def language_names() -> dict[str, str]:
    return {lang.code: lang.name for lang in LANGUAGES}
