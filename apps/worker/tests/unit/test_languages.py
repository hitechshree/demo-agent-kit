"""Task 3.4 languages (ADR 0039): catalog, lines files, localised commands, claims, voices."""

from __future__ import annotations

import re
from pathlib import Path
from typing import Any

import pytest
import yaml

from demo_agent.agent import prompts
from demo_agent.agent.speech_filter import SpeechFilter, ascii_digits
from demo_agent.contracts.models import MeetingCommandKind
from demo_agent.i18n import languages as langs
from demo_agent.i18n.claims import LocalizedClaimCheck, has_word, speech_filter_for
from demo_agent.i18n.commands import match_localized_command, script_tokens
from demo_agent.i18n.lines import (
    LINES_DIR,
    REQUIRED_KEYS,
    LinesError,
    filler_texts,
    lines_for,
    load_lines,
    parse_lines,
    will_confirm_line,
)
from demo_agent.i18n.voices import PersonaVoice, is_safe_voice_id
from demo_agent.knowledge.map_client import load_map
from demo_agent.meeting.disclosure import disclosure_text, spoken_disclosure
from demo_agent.session.context import PersonaInfo
from demo_agent.spikes.browser import FIXTURE_MAP
from demo_agent.voice import cascaded, fillers
from demo_agent.voice.pipeline import VoiceConfig, VoiceConfigError, piper_voice_file

CODES = langs.SUPPORTED_CODES
NON_ENGLISH = tuple(c for c in CODES if c != "en")
NAME = "Ava"


# ------------------------------------------------------------------------------------------------ catalog
def test_catalog_has_26_unique_languages_including_the_scheduled_indian_ones() -> None:
    assert len(CODES) == 26 == len(set(CODES))
    indian = [
        "as",
        "bn",
        "brx",
        "doi",
        "gu",
        "hi",
        "kn",
        "ks",
        "kok",
        "mai",
        "ml",
        "mni",
        "mr",
        "ne",
        "or",
        "pa",
        "sa",
        "sat",
        "sd",
        "ta",
        "te",
        "ur",
    ]
    assert set(indian) <= set(CODES)
    assert {"en", "ar", "de", "es"} <= set(CODES)


def test_catalog_lookup_and_names() -> None:
    assert langs.get("hi-IN") is langs.BY_CODE["hi"]
    assert langs.is_supported("TA") and not langs.is_supported("fr") and not langs.is_supported(None)
    assert langs.language_name("mr") == "Marathi"
    assert langs.language_name("fr") == "fr" and langs.language_name(None) == "English"
    assert langs.language_names()["sat"] == "Santali"
    assert cascaded.LANGUAGE_NAMES["kok"] == "Konkani"
    assert all(lang.rtl for lang in langs.LANGUAGES if lang.script == "Arab")


# ------------------------------------------------------------------------------------------------- lines
def test_there_is_exactly_one_lines_file_per_supported_language() -> None:
    assert sorted(p.stem for p in LINES_DIR.glob("*.yaml")) == sorted(CODES)


@pytest.mark.parametrize("code", CODES)
def test_every_lines_file_has_all_required_keys_and_valid_content(code: str) -> None:
    path = LINES_DIR / f"{code}.yaml"
    raw = yaml.safe_load(path.read_text(encoding="utf-8"))
    assert set(REQUIRED_KEYS) <= set(raw)
    assert set(raw["commands"]) == {"pause", "resume", "stop_recording", "leave"}
    lines = load_lines(code)
    assert lines.language == code and len(lines.fillers) >= 2
    for recorded in (False, True):
        chat = lines.chat_disclosure(name=NAME, tenant="Acme", product="Acme CRM", recorded=recorded)
        spoken = lines.spoken_disclosure(name=NAME, tenant="Acme", product="Acme CRM", recorded=recorded)
        assert NAME in chat and "Acme" in chat and "Acme CRM" in chat and NAME in spoken
        assert "{" not in chat + spoken
    if code != "en":
        assert "needs native-speaker review" in path.read_text(encoding="utf-8").splitlines()[0]
        assert lines.claim_words.money and lines.claim_words.offer


@pytest.mark.parametrize("code", CODES)
def test_chat_disclosure_teaches_a_stop_recording_command_that_works(code: str) -> None:
    lines = load_lines(code)
    chat = lines.chat_disclosure(name=NAME, tenant="Acme", product="CRM", recorded=True).lower()
    phrase = next(p for p in lines.commands.stop_recording if p.lower() in chat)
    said = f"{NAME}, {phrase}"
    assert match_localized_command(said, NAME, [code]) is MeetingCommandKind.stop_recording


def test_english_lines_match_the_existing_english_strings() -> None:
    en = load_lines("en")
    assert en.will_confirm == prompts.WILL_CONFIRM_EN
    for recorded in (False, True):
        assert en.chat_disclosure(name=NAME, tenant="T", product="P", recorded=recorded) == disclosure_text(
            NAME, "T", "P", recorded
        )
        assert en.spoken_disclosure(
            name=NAME, tenant="T", product="P", recorded=recorded
        ) == spoken_disclosure(NAME, "T", recorded)
    assert fillers.FILLER_TEXTS["en"] == ("Sure,", "Okay,", "Let me check,")
    assert fillers.FILLER_TEXTS["hi"] == ("ज़रूर,", "ठीक है,", "एक पल,")
    assert set(filler_texts()) == set(CODES)


def test_lines_fallback_and_parse_errors() -> None:
    assert lines_for("fr").language == "en" and lines_for("hi-IN").language == "hi"
    assert will_confirm_line(None) == prompts.WILL_CONFIRM_EN
    with pytest.raises(KeyError):
        load_lines("fr")
    with pytest.raises(LinesError, match="mapping"):
        parse_lines(["x"], "x.yaml")
    with pytest.raises(LinesError, match="missing keys commands"):
        parse_lines({k: "x" for k in REQUIRED_KEYS if k != "commands"}, "x.yaml")
    good: dict[str, Any] = yaml.safe_load((LINES_DIR / "en.yaml").read_text(encoding="utf-8"))
    with pytest.raises(LinesError):
        parse_lines({**good, "fillers": ["one"]}, "x.yaml")
    plain = parse_lines({**good, "disclosure_chat": "Hi, I'm {name}."}, "x.yaml")
    assert plain.chat_disclosure(name="A", tenant="t", product="p", recorded=True) == "Hi, I'm A."


# ---------------------------------------------------------------------------------------------- commands
@pytest.mark.parametrize("code", CODES)
def test_every_localised_command_phrase_is_recognised_after_the_name(code: str) -> None:
    lines = load_lines(code)
    for kind in MeetingCommandKind:
        for phrase in lines.commands.phrases(kind.value):
            assert match_localized_command(f"{NAME}, {phrase}", NAME, [code]) is kind, phrase


@pytest.mark.parametrize("code", NON_ENGLISH)
def test_leave_and_resume_must_end_the_utterance(code: str) -> None:
    lines = load_lines(code)
    leave = lines.commands.leave[0]
    assert match_localized_command(f"{NAME} {leave} Acme invoices reports", NAME, [code]) is None
    assert match_localized_command(f"{leave} {NAME}", NAME, [code]) is None


def test_localised_commands_need_the_name_and_a_session_language() -> None:
    assert match_localized_command("रुको", NAME, ["hi"]) is None
    assert match_localized_command("Ava, रुको", NAME, ["ta"]) is None
    assert match_localized_command("Ava, रुको", NAME, ["xx", "hi"]) is MeetingCommandKind.pause
    assert match_localized_command("एवा, रुकिए", NAME, ["hi"], aliases=["एवा"]) is MeetingCommandKind.pause
    assert match_localized_command("Ava, pause", NAME, ["hi"]) is MeetingCommandKind.pause  # English first
    assert match_localized_command("Ava, कृपया आप जा सकते हैं धन्यवाद", NAME, ["hi"]) is MeetingCommandKind.leave


def test_script_tokens_keep_vowel_signs_together() -> None:
    assert script_tokens("एवा, रुकिए प्लीज़!") == ["एवा", "रुकिए", "प्लीज़"]
    assert script_tokens("  ") == []


# ------------------------------------------------------------------------------------------------ claims
SUPPORTED_CHUNK = "Starter costs 500 euro (500 rupees or 500 dollars) per user per month."


@pytest.mark.parametrize("code", NON_ENGLISH)
def test_will_confirm_detection_per_language(code: str) -> None:
    """An unsupported amount with a local money word becomes that language's will-confirm line."""
    lines = load_lines(code)
    money = lines.claim_words.money[0]
    sf = speech_filter_for(code, [code])
    sf.new_turn(())
    out = sf.apply(f"Starter 500 {money}.")
    assert out.filtered and out.text == lines.will_confirm and out.open_question
    sf.new_turn((SUPPORTED_CHUNK,))
    assert not sf.apply(f"Starter 500 {money}.").filtered
    sf.new_turn((SUPPORTED_CHUNK,))
    offered = sf.apply(f"Starter {lines.claim_words.offer[0]}.")
    assert offered.filtered and offered.text == lines.will_confirm


def test_native_digits_and_symbols_are_checked_against_chunks() -> None:
    assert ascii_digits("₹५०० \u0665\u0660٪") == "₹500 50٪"
    sf = speech_filter_for("hi", ["hi"])
    sf.new_turn((SUPPORTED_CHUNK,))
    assert not sf.apply("Starter ₹५०० प्रति माह है।").filtered
    sf.new_turn(())
    assert sf.apply("Starter ₹५०० प्रति माह है।").text == load_lines("hi").will_confirm
    check = LocalizedClaimCheck.for_languages(["ar", "zz"])
    assert check("خصم \u0665\u0660٪", []) == "unsupported_price"
    assert check("نسبة \u0665\u0660٪", ["50% off"]) is None
    assert check("Acme hat 3 Rechnungen", []) is None


def test_has_word_rules() -> None:
    assert has_word("10 euro", "euro") and not has_word("europa 10", "euro")
    assert has_word("५०० रुपये में", "रुपये") and not has_word("सोरुपये", "रुपये")
    assert has_word("\u0665\u0660٪", "٪")


def test_speech_filter_splits_on_other_scripts_full_stops_and_switches_line() -> None:
    sf = SpeechFilter("x")
    sentences, rest = sf.split_sentences("یہ ہے\u06d4 دوسرا؟ ᱱᱚᱶᱟ᱾ ꯃꯁꯤ꯫ rest")
    assert sentences == ["یہ ہے\u06d4", "دوسرا؟", "ᱱᱚᱶᱟ᱾", "ꯃꯁꯤ꯫"] and rest == "rest"
    sf.set_will_confirm_line("NEW")
    sf.new_turn(())
    assert sf.apply("It costs $49 per seat.").text == "NEW"


# ------------------------------------------------------------------------------------------------ voices
def test_persona_voice_per_language_resolution() -> None:
    voice = PersonaVoice.model_validate(
        {
            "provider": "piper",
            "voice_id": "en_US-amy-medium",
            "voices": {"hi-IN": "hi_IN-rohan-medium", "ta": "../../etc/passwd", "bn": " "},
            "extra": 1,
        }
    )
    assert voice.voices == {"hi": "hi_IN-rohan-medium"}
    assert voice.voice_for("hi") == "hi_IN-rohan-medium"
    assert voice.voice_for("en") == "en_US-amy-medium"
    assert voice.voice_for("de") == "de_DE-thorsten-medium"  # catalog default
    assert voice.voice_for("ta") is None  # no local voice, unsafe id dropped
    assert voice.voices_for(("en", "hi", "ta")) == {"en": "en_US-amy-medium", "hi": "hi_IN-rohan-medium"}
    cloud = PersonaVoice(provider="vendor", voice_id="../x")
    assert cloud.voice_id is None and cloud.voice_for("de") is None
    assert (
        is_safe_voice_id("en-IN-NeerjaNeural")
        and not is_safe_voice_id("a/b")
        and not is_safe_voice_id("a..b")
    )


def test_session_context_persona_carries_the_voice() -> None:
    info = PersonaInfo.model_validate(
        {"id": "0190d9a8-0000-7000-8000-000000000001", "name": "Ava", "voice": {"voices": {"hi": "v1"}}}
    )
    assert info.voice.voice_for("hi") == "v1"
    assert PersonaInfo.model_validate({"id": "0190d9a8-0000-7000-8000-000000000001", "name": "A"}).voice


def test_pipeline_uses_the_persona_piper_voice() -> None:
    cfg = VoiceConfig(tts_voices=(("hi", "hi_IN-rohan-medium"),))
    assert piper_voice_file(cfg, "hi") == "hi_IN-rohan-medium.onnx"
    assert piper_voice_file(cfg, "en") == "en_US-lessac-medium.onnx"
    assert piper_voice_file(VoiceConfig(tts_voices=(("en", "x.onnx"),)), "en") == "x.onnx"
    with pytest.raises(VoiceConfigError):
        piper_voice_file(VoiceConfig(tts_voices=(("en", "../x"),)), "en")


# ----------------------------------------------------------------------------------------------- prompts
def test_system_prompt_uses_the_reply_language_will_confirm_line() -> None:
    product_map = load_map(Path(FIXTURE_MAP), "http://fixture.test")
    ctx = prompts.PromptContext(product_map=product_map, tenant_name="T", reply_language="hi",
                                reply_language_name="Hindi")  # fmt: skip
    text = prompts.render_system(ctx)
    assert load_lines("hi").will_confirm in text and "Reply in Hindi" in text


def test_admin_console_language_list_matches_the_catalog() -> None:
    ts = Path(__file__).resolve().parents[3] / "admin-console/src/app/features/personas/languages.ts"
    rows = re.findall(
        r"\{ code: '([a-z]+)', name: '([^']+)', localVoice: (?:'([^']+)'|null) \}", ts.read_text("utf-8")
    )
    assert [(c, n, v or None) for c, n, v in rows] == [
        (lang.code, lang.name, lang.piper_voice) for lang in langs.LANGUAGES
    ]


# ------------------------------------------------------------------------------------- after merging main
def test_agent_fixed_lines_use_the_localised_will_confirm_line() -> None:
    from demo_agent.agent import lines as agent_lines

    assert agent_lines.HI.will_confirm == load_lines("hi").will_confirm
    assert agent_lines.EN.will_confirm == load_lines("en").will_confirm
    assert agent_lines.lines_for("hi-IN") is agent_lines.HI
    ta = agent_lines.lines_for("ta")
    assert ta.will_confirm == load_lines("ta").will_confirm and ta.closing == agent_lines.EN.closing
    assert set(agent_lines.LINES) == set(CODES)
    assert agent_lines.language_name("kok") == "Konkani" and agent_lines.language_name("xx") == "xx"
    assert agent_lines.localize(agent_lines.EN.will_confirm, "de") == load_lines("de").will_confirm


def test_meeting_lines_for_languages_without_a_meeting_file_come_from_i18n() -> None:
    from demo_agent.meeting import lines as meeting_lines
    from demo_agent.meeting.commands import match_command

    ta = meeting_lines.load("ta-IN")
    assert ta.language == "ta" and not meeting_lines.has_own_lines("ta") and meeting_lines.has_own_lines("hi")
    assert next(c.kind for c in ta.commands) == MeetingCommandKind.stop_recording
    assert ta.replies == meeting_lines.load("en").replies
    codes = [lines.language for lines in meeting_lines.all_lines()]
    assert codes[:2] == ["en", "hi"] and sorted(codes) == sorted(CODES)
    assert match_command("Eva, பதிவை நிறுத்து", "Eva") == MeetingCommandKind.stop_recording
    assert match_command("Eva, நீங்கள் போகலாம் நன்றி", "Eva") == MeetingCommandKind.leave
    assert match_command("Eva, bitte Aufnahme stoppen", "Eva") == MeetingCommandKind.stop_recording
    assert match_command("Eva, puedes irte a la página de facturas", "Eva") is None  # leave must end it
    assert match_command("Eva, show me the reports page", "Eva") is None


def test_meeting_disclosure_in_languages_without_a_meeting_file() -> None:
    ta = load_lines("ta")
    for recorded in (False, True):
        assert disclosure_text("Eva", "T", "P", recorded, "ta") == ta.chat_disclosure(
            name="Eva", tenant="T", product="P", recorded=recorded
        )
        assert spoken_disclosure("Eva", "T", recorded, "ta") == ta.spoken_disclosure(
            name="Eva", tenant="T", product="", recorded=recorded
        )
    assert disclosure_text("Eva", "T", "P", False, "ta", {"ta": " custom "}) == "custom"
    assert disclosure_text("Eva", "T", "P", False, "hi").startswith("नमस्ते")  # the meeting file still wins


def test_persona_disclosure_texts_reach_meeting_mode() -> None:
    from demo_agent.session.context import SessionContext
    from demo_agent.session.meeting_runner import meeting_persona
    from tests.unit.conftest import context_dict

    data = context_dict()
    data["persona"]["disclosure_text"] = {"en": " Hello. ", "hi": 3, "ta": "  "}
    ctx = SessionContext.model_validate(data)
    assert ctx.persona.disclosure_text == {"en": "Hello."}
    meeting: Any = type("M", (), {"bot_name": None})()
    assert dict(meeting_persona(meeting, ctx).disclosure_texts) == {"en": "Hello."}
    data["persona"]["disclosure_text"] = "nope"
    assert SessionContext.model_validate(data).persona.disclosure_text == {}


def test_persona_piper_voices_are_used_only_when_installed(tmp_path: Path) -> None:
    from demo_agent.voice.pipeline import with_persona_voices

    (tmp_path / "piper").mkdir()
    (tmp_path / "piper" / "hi_IN-rohan-medium.onnx").write_bytes(b"")
    cfg = VoiceConfig(models_root=tmp_path)
    voice = PersonaVoice(voice_id="en_US-amy-medium", voices={"hi": "hi_IN-rohan-medium"})
    assert with_persona_voices(cfg, voice).tts_voices == (("hi", "hi_IN-rohan-medium"),)  # amy not installed
    assert with_persona_voices(cfg, PersonaVoice()).tts_voices == ()  # catalog defaults = built-in files
    sarvam = VoiceConfig(models_root=tmp_path, tts_provider="sarvam")
    assert with_persona_voices(sarvam, voice) is sarvam
    assert with_persona_voices(cfg, PersonaVoice(provider="vendor", voice_id="x")) is cfg


def test_sarvam_tts_languages_are_all_in_the_catalog() -> None:
    from demo_agent.voice.tts.sarvam import BULBUL_LANGUAGES

    assert set(BULBUL_LANGUAGES) <= set(CODES)
