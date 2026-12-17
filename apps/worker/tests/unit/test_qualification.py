"""Qualification, pacing, lead score and lead capture (04-worker.md 9.3)."""

from __future__ import annotations

import pytest
import structlog

from demo_agent.agent.prompts import Persona, QualificationField
from demo_agent.agent.qualification import (
    MAX_VALUE_CHARS,
    Qualification,
    extract_email,
    extract_goal,
    extract_name,
    is_free_mail,
)

FIELDS = Persona().qualification_fields  # role is required, 4 optional


def make() -> Qualification:
    return Qualification(FIELDS)


def test_record_known_field() -> None:
    q = make()
    result = q.record("role", "  Head   of Sales ", 0.9)
    assert result.ok and result.error_code is None
    value = q.value("role")
    assert value is not None
    assert value.value == "Head of Sales"
    assert value.confidence == 0.9


def test_record_unknown_field_lists_valid_keys() -> None:
    result = make().record("favourite_colour", "blue")
    assert not result.ok
    assert result.error_code == "INVALID_ARGS"
    assert result.valid_fields == tuple(f.key for f in FIELDS)
    assert "role" in result.message


def test_record_empty_value_is_rejected() -> None:
    result = make().record("role", "   ")
    assert not result.ok and result.error_code == "INVALID_ARGS"


def test_value_is_capped_and_confidence_clamped() -> None:
    q = make()
    q.record("role", "x" * 500, 3.0)
    q.record("team_size", "40", -1.0)
    q.record("timeline", "Q3", float("nan"))
    q.record("current_tool", "Excel")
    role, team, timeline, tool = (q.value(k) for k in ("role", "team_size", "timeline", "current_tool"))
    assert role is not None and len(role.value) == MAX_VALUE_CHARS and role.confidence == 1.0
    assert team is not None and team.confidence == 0.0
    assert timeline is not None and timeline.confidence == 0.8
    assert tool is not None and tool.confidence == 0.8


def test_record_overwrites_previous_value() -> None:
    q = make()
    q.record("role", "Analyst")
    q.record("role", "CFO", 1.0)
    assert q.prompt_view() == {"role": "CFO"}


def test_lead_score_formula() -> None:
    q = make()
    assert q.lead_score_preview() == 0
    q.record("role", "CFO", 1.0)  # weight 2 of total 6 -> 60 * 2/6 = 20
    assert q.lead_score_preview() == 20
    q.record("team_size", "40", 0.5)  # +60 * 0.5/6 = 5
    assert q.lead_score_preview() == 25
    q.capture_from_utterance("My name is Priya, priya@acme.com, I want to see the reports.")
    assert q.lead_score_preview() == 25 + 15 + 10 + 15


def test_lead_score_free_mail_and_cap() -> None:
    q = make()
    for f in FIELDS:
        q.record(f.key, "yes", 1.0)
    q.capture_from_utterance("I'm Raj, raj@gmail.com, looking for invoicing.")
    assert q.free_mail
    assert q.lead_score_preview() == 60 + 5 + 10 + 15
    assert Qualification([]).lead_score_preview() == 0


def test_snapshot_and_prompt_view() -> None:
    q = make()
    q.record("role", "CFO", 0.7)
    q.capture_from_utterance("This is Anna Lee, anna@acme.io")
    snap = q.snapshot()
    assert snap["fields"] == {"role": {"value": "CFO", "confidence": 0.7}}
    assert snap["visitor"] == {"name": "Anna Lee", "email": "anna@acme.io", "goal": None, "free_mail": False}
    assert snap["lead_score_preview"] == q.lead_score_preview()
    assert "anna@acme.io" not in str(q.prompt_view())


def test_next_field_prefers_required() -> None:
    q = make()
    first = q.next_field()
    assert first is not None and first.key == "role"
    q.record("role", "CFO")
    second = q.next_field()
    assert second is not None and second.key == "team_size"


def test_may_ask_pacing() -> None:
    q = make()
    assert q.may_ask(0, buyer_question_unanswered=False)
    assert not q.may_ask(0, buyer_question_unanswered=True)
    q.note_asked(1)
    assert not q.may_ask(2, buyer_question_unanswered=False)
    assert q.may_ask(3, buyer_question_unanswered=False)
    assert not q.may_ask(3, buyer_question_unanswered=True)


def test_may_ask_false_when_everything_known() -> None:
    q = Qualification([QualificationField("role", "Role?", required=True)])
    q.record("role", "CFO")
    assert not q.may_ask(10, buyer_question_unanswered=False)


@pytest.mark.parametrize(
    ("text", "name"),
    [
        ("Hi, I'm Priya from Acme.", "Priya"),
        ("my name is priya sharma", "Priya"),
        ("My name is Priya Sharma and I run ops.", "Priya Sharma"),
        ("Hello, this is John Smith.", "John Smith"),
        ("call me Sam", "Sam"),
        ("I'm looking for reports. I am Lena.", "Lena"),
    ],
)
def test_extract_name(text: str, name: str) -> None:
    assert extract_name(text) == name


@pytest.mark.parametrize(
    "text",
    ["I'm looking for reports", "this is great", "i'm priya", "I am Interested in pricing", "nothing here"],
)
def test_extract_name_rejects_non_names(text: str) -> None:
    assert extract_name(text) is None


def test_extract_email_written_and_spoken() -> None:
    assert extract_email("Reach me at Priya.S@Acme.co.in please") == "priya.s@acme.co.in"
    assert extract_email("it's priya at acme dot com") == "priya@acme.com"
    assert extract_email("no email here") is None


@pytest.mark.parametrize(
    ("email", "free"),
    [
        ("a@gmail.com", True),
        ("a@yahoo.co.in", True),
        ("a@outlook.com", True),
        ("a@me.com", True),
        ("a@proton.me", True),
        ("a@rediffmail.com", True),
        ("a@acme.com", False),
        ("a@mail.acme.com", False),
    ],
)
def test_is_free_mail(email: str, free: bool) -> None:
    assert is_free_mail(email) is free


def test_extract_goal() -> None:
    assert extract_goal("I want to see how invoicing works. Thanks") == "how invoicing works"
    assert extract_goal("We're looking for a better CRM, honestly") == "a better CRM, honestly"
    assert extract_goal("hello") is None
    assert extract_goal("show me .") is None


def test_capture_sets_fields_once_and_masks_email_in_logs() -> None:
    q = make()
    with structlog.testing.capture_logs() as logs:
        captured = q.capture_from_utterance("Hi, I'm Priya, priya@acme.com. I want to see the reports.")
    assert captured == ["visitor_name", "visitor_email", "goal"]
    assert (q.visitor_name, q.visitor_email, q.goal) == ("Priya", "priya@acme.com", "the reports")
    assert not q.free_mail
    assert "priya@acme.com" not in str(logs)
    assert any(e.get("email") == "p***@acme.com" for e in logs)
    assert q.capture_from_utterance("I'm Bob, bob@x.com, I want to see billing.") == []
    assert q.visitor_name == "Priya"


def test_capture_nothing_logs_nothing() -> None:
    with structlog.testing.capture_logs() as logs:
        assert make().capture_from_utterance("okay") == []
    assert logs == []


def test_record_logs_no_value() -> None:
    q = make()
    with structlog.testing.capture_logs() as logs:
        q.record("role", "secret-ish value")
    assert "secret-ish" not in str(logs)
