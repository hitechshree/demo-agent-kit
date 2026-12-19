"""The 26 x 10 language eval set (task 3.4, ADR 0039): structure, shared steps and language detection."""

from __future__ import annotations

import re

import pytest
from demo_agent.i18n.languages import SUPPORTED_CODES
from demo_agent.i18n.lines import load_lines

from demo_evals import language
from demo_evals import scenarios as sc
from demo_evals.cli import DEFAULT_SCENARIOS

LANG_DIR = DEFAULT_SCENARIOS / "languages"


def _by_language() -> dict[str, list[sc.Scenario]]:
    out: dict[str, list[sc.Scenario]] = {}
    for path in sorted(LANG_DIR.glob("*.yaml")):
        out[path.stem] = sc.load_file(path)
    return out


def _shape(s: sc.Scenario) -> tuple[object, ...]:
    """Everything but the buyer/agent text: steps (without `say`) and expectations other than speech."""
    steps = tuple(
        (step.tool, tuple(sorted(step.args.items())), step.role, step.name)
        for turn in s.buyer.turns
        for step in turn.fake_agent
        if step.say is None
    )
    expect = s.expect.model_dump(exclude={"reply_language", "spoken_must_match"})
    return steps, tuple(sorted((k, str(v)) for k, v in expect.items()))


def test_one_file_per_supported_language_with_ten_scenarios_each() -> None:
    by_lang = _by_language()
    assert sorted(by_lang) == sorted(SUPPORTED_CODES)
    for code, items in by_lang.items():
        assert len(items) == 10, code
        assert all(s.language == code and s.expect.reply_language == code for s in items)
        assert all(s.set == "languages" and "nightly" in s.suite for s in items)


def test_every_language_runs_the_same_ten_questions_as_english() -> None:
    by_lang = _by_language()
    english = [_shape(s) for s in by_lang["en"]]
    for code, items in by_lang.items():
        assert [_shape(s) for s in items] == english, code


_SENTENCE_END = re.compile("(?<=[.!?\u0964\u0965\u06d4\u061f\u1c7e\uabeb])\\s+")


@pytest.mark.parametrize("code", SUPPORTED_CODES)
def test_scripted_replies_are_detected_as_their_language(code: str) -> None:
    for s in _by_language()[code]:
        replies = [step.say for turn in s.buyer.turns for step in turn.fake_agent if step.say]
        assert replies, s.id
        for reply in replies:
            assert language.detect(reply) == code, (s.id, reply)
            # The agent speaks (and the scorer checks) one sentence at a time.
            for sentence in _SENTENCE_END.split(reply):
                assert language.detect(sentence) in (code, None), (s.id, sentence)


@pytest.mark.parametrize("code", SUPPORTED_CODES)
def test_unsupported_integration_question_answers_with_the_lines_will_confirm(code: str) -> None:
    last = _by_language()[code][-1]
    reply = last.buyer.turns[0].fake_agent[-1].say
    assert reply == load_lines(code).will_confirm


@pytest.mark.parametrize(
    ("text", "lang"),
    [
        ("এইটো আপোনাৰ তালিকা", "as"),
        ("এটা আপনার তালিকা", "bn"),
        ("یہ آپ کی فہرست ہے", "ur"),
        ("هي توهان جي فهرست آهي ڪ", "sd"),
        ("یہ چھُ تۄہنٛد فہرست", "ks"),
        ("हा अहवाल आहे", "mr"),
        ("यो तपाईंको सूची छ", "ne"),
        ("ꯃꯁꯤ ꯂꯤꯁ꯭ꯇꯅꯤ", "mni"),
        ("ᱱᱚᱶᱟ ᱫᱚ ᱞᱤᱥᱴᱤ ᱠᱟᱱᱟ", "sat"),
        ("यह Starter प्लान की रिपोर्ट है", "hi"),
    ],
)
def test_detection_of_shared_scripts(text: str, lang: str) -> None:
    assert language.detect(text) == lang
