"""Qualification and lead capture (04-worker.md section 9.3).

- `record` backs the `record_qualification` tool: value + confidence per persona field.
- `may_ask` / `note_asked`: at most one qualification question per 2 turns, never while a buyer question is
  unanswered.
- `capture_from_utterance`: name, work email and goal from what the buyer says early in the session (the
caller   decides the ~30 s window). Emails are personal data: they are only logged masked (hard rule 12).
- `lead_score_preview` (0-100): 60 points for persona fields (required fields weigh 2, optional 1, each scaled
  by confidence), +15 work email (+5 for a free-mail address), +10 name, +15 goal.
"""

from __future__ import annotations

import re
from collections.abc import Sequence
from dataclasses import dataclass
from typing import Any

import structlog

from demo_agent.agent.prompts import QualificationField
from demo_agent.telemetry.redact import mask_email

log = structlog.get_logger(__name__)

MAX_VALUE_CHARS = 200
DEFAULT_CONFIDENCE = 0.8
TURNS_BETWEEN_QUESTIONS = 2
FIELDS_POINTS = 60
WORK_EMAIL_POINTS = 15
FREE_EMAIL_POINTS = 5
NAME_POINTS = 10
GOAL_POINTS = 15
REQUIRED_WEIGHT = 2.0
OPTIONAL_WEIGHT = 1.0

FREE_MAIL_LABELS_TEXT = (
    "gmail googlemail yahoo ymail rocketmail outlook hotmail live msn icloud proton protonmail pm "
    "aol gmx yandex rediffmail zohomail mail inbox fastmail tutanota tuta qq 163 126 web orange "
    "free seznam libero"
)
FREE_MAIL_LABELS = frozenset(FREE_MAIL_LABELS_TEXT.split())
FREE_MAIL_DOMAINS = frozenset({"me.com", "mac.com"})
_SECOND_LEVEL = frozenset({"co", "com", "net", "org", "ac"})

EMAIL = re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}\b")
SPOKEN_EMAIL = re.compile(r"(?i)\b([a-z0-9._-]+)\s+at\s+([a-z0-9-]+(?:\s+dot\s+[a-z0-9-]+)+)\b")
# Name triggers. "my name is" / "call me" accept a lower-case name (STT output); "I'm" / "this is" need a
# capitalised word, because "I'm looking" or "this is great" are not names.
_NAME_STRICT = re.compile(
    r"(?i:\b(?:my name is|my name's|call me))\s+([A-Za-z][A-Za-z'-]+)(\s+[A-Z][A-Za-z'-]+)?"
)
_NAME_LOOSE = re.compile(
    r"(?i:\b(?:i'm|i am|this is|it's|here is))\s+([A-Z][A-Za-z'-]+)(\s+[A-Z][A-Za-z'-]+)?"
)
_NOT_NAMES_TEXT = (
    "looking trying interested here just not so very really from with the a an great good fine ok "
    "okay sure calling working wondering curious new going glad happy excited sorry it what about "
    "in on at for awesome cool nice amazing interesting perfect exactly helpful hi hello also "
    "still currently responsible part head in-charge our my your all"
)
_NOT_NAMES = frozenset(_NOT_NAMES_TEXT.split())
GOAL = re.compile(
    r"(?i)\b(?:i (?:want|wanted|would like|'d like) to (?:see|know|understand|learn(?: about)?|explore)"
    r"|i'?m looking for|i am looking for|we'?re looking for|we are looking for|looking for"
    r"|(?:i'?m|we'?re|i am|we are) interested in|show me|i need|we need)\s+(.+?)(?:[.!?]|$)"
)


@dataclass(frozen=True)
class RecordResult:
    ok: bool
    field: str
    message: str
    error_code: str | None = None
    valid_fields: tuple[str, ...] = ()


@dataclass(frozen=True)
class QualificationValue:
    value: str
    confidence: float


def is_free_mail(email: str) -> bool:
    domain = email.rpartition("@")[2].lower()
    if domain in FREE_MAIL_DOMAINS:
        return True
    labels = domain.split(".")[:-1]  # without the TLD
    if len(labels) > 1 and labels[-1] in _SECOND_LEVEL:  # yahoo.co.in
        labels = labels[:-1]
    return bool(labels) and labels[-1] in FREE_MAIL_LABELS


def _clean_value(value: str) -> str:
    text = " ".join(value.split())
    return text[:MAX_VALUE_CHARS]


def _clamp(confidence: float | None) -> float:
    if confidence is None:
        return DEFAULT_CONFIDENCE
    if confidence != confidence:  # NaN
        return DEFAULT_CONFIDENCE
    return min(1.0, max(0.0, float(confidence)))


class Qualification:
    def __init__(self, fields: Sequence[QualificationField]) -> None:
        self._fields = {f.key: f for f in fields}
        self._values: dict[str, QualificationValue] = {}
        self._last_asked: int | None = None
        self.visitor_name: str | None = None
        self.visitor_email: str | None = None
        self.goal: str | None = None
        self.free_mail: bool = False

    @property
    def field_keys(self) -> tuple[str, ...]:
        return tuple(self._fields)

    # --- record_qualification -----------------------------------------------------------------------------
    def record(self, field: str, value: str, confidence: float | None = None) -> RecordResult:
        key = field.strip()
        if key not in self._fields:
            return RecordResult(
                ok=False,
                field=key,
                message=f"Unknown field. Valid fields: {', '.join(self._fields)}",
                error_code="INVALID_ARGS",
                valid_fields=self.field_keys,
            )
        cleaned = _clean_value(value)
        if not cleaned:
            return RecordResult(
                ok=False, field=key, message="Value is empty.", error_code="INVALID_ARGS",
                valid_fields=self.field_keys,
            )  # fmt: skip
        self._values = {**self._values, key: QualificationValue(cleaned, _clamp(confidence))}
        log.info(
            "qualification.recorded", field=key, value_chars=len(cleaned), score=self.lead_score_preview()
        )
        return RecordResult(ok=True, field=key, message="Recorded.")

    def value(self, field: str) -> QualificationValue | None:
        return self._values.get(field)

    def next_field(self) -> QualificationField | None:
        """First unanswered required field, else the first unanswered optional one."""
        open_fields = [f for f in self._fields.values() if f.key not in self._values]
        required = [f for f in open_fields if f.required]
        candidates = required or open_fields
        return candidates[0] if candidates else None

    # --- pacing -------------------------------------------------------------------------------------------
    def may_ask(self, turn_index: int, buyer_question_unanswered: bool) -> bool:
        if buyer_question_unanswered or self.next_field() is None:
            return False
        return self._last_asked is None or turn_index - self._last_asked >= TURNS_BETWEEN_QUESTIONS

    def note_asked(self, turn_index: int) -> None:
        self._last_asked = turn_index

    # --- views --------------------------------------------------------------------------------------------
    def snapshot(self) -> dict[str, Any]:
        """Full state for the Leads page / session events. Contains the raw email: never log it."""
        return {
            "fields": {k: {"value": v.value, "confidence": v.confidence} for k, v in self._values.items()},
            "visitor": {
                "name": self.visitor_name,
                "email": self.visitor_email,
                "goal": self.goal,
                "free_mail": self.free_mail,
            },
            "lead_score_preview": self.lead_score_preview(),
        }

    def prompt_view(self) -> dict[str, str]:
        """What the system prompt's `qualification_json` shows: field values only, no email."""
        return {k: v.value for k, v in self._values.items()}

    def lead_score_preview(self) -> int:
        total_weight = sum(REQUIRED_WEIGHT if f.required else OPTIONAL_WEIGHT for f in self._fields.values())
        earned = sum(
            (REQUIRED_WEIGHT if self._fields[k].required else OPTIONAL_WEIGHT) * v.confidence
            for k, v in self._values.items()
        )
        score = FIELDS_POINTS * earned / total_weight if total_weight else 0.0
        if self.visitor_email:
            score += FREE_EMAIL_POINTS if self.free_mail else WORK_EMAIL_POINTS
        if self.visitor_name:
            score += NAME_POINTS
        if self.goal:
            score += GOAL_POINTS
        return max(0, min(100, round(score)))

    # --- lead capture -------------------------------------------------------------------------------------
    def capture_from_utterance(self, text: str) -> list[str]:
        """Sets visitor name, email (and `free_mail`) and goal when found and not already known."""
        captured: list[str] = []
        if self.visitor_name is None and (name := extract_name(text)):
            self.visitor_name = name
            captured.append("visitor_name")
        if self.visitor_email is None and (email := extract_email(text)):
            self.visitor_email = email
            self.free_mail = is_free_mail(email)
            captured.append("visitor_email")
        if self.goal is None and (goal := extract_goal(text)):
            self.goal = goal
            captured.append("goal")
        if captured:
            log.info(
                "lead.captured",
                fields=captured,
                email=mask_email(self.visitor_email)
                if "visitor_email" in captured and self.visitor_email
                else None,
                free_mail=self.free_mail,
            )
        return captured


def extract_name(text: str) -> str | None:
    for pattern in (_NAME_STRICT, _NAME_LOOSE):
        for m in pattern.finditer(text):
            first = m.group(1)
            if first.lower() in _NOT_NAMES:
                continue
            parts = [first]
            second = (m.group(2) or "").strip()
            if second and second.lower() not in _NOT_NAMES:
                parts.append(second)
            return " ".join(p[:1].upper() + p[1:] for p in parts)
    return None


def extract_email(text: str) -> str | None:
    if m := EMAIL.search(text):
        return m.group(0).lower()
    if m := SPOKEN_EMAIL.search(text):
        domain = re.sub(r"(?i)\s+dot\s+", ".", m.group(2))
        return f"{m.group(1)}@{domain}".lower()
    return None


def extract_goal(text: str) -> str | None:
    if m := GOAL.search(text):
        goal = " ".join(m.group(1).split()).strip(" ,;:.!?")
        return goal[:MAX_VALUE_CHARS] or None
    return None
