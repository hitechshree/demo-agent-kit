"""The session context from Core.Api (`GET /internal/v1/worker/session`, ADR 0015) with the worker JWT.

Everything the worker needs beyond AssignSession: the app (URLs, allowlist, login hints, reset), the pinned
product
map version, forbidden rules, persona and tenant flags. No credential is ever in it (hard rule 4).
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any
from uuid import UUID

import httpx
from pydantic import BaseModel, ConfigDict, Field, ValidationError, field_validator

from demo_agent.agent.playbooks import Playbook
from demo_agent.browser.safe_regex import compile_rule_regex
from demo_agent.i18n.voices import PersonaVoice
from demo_agent.knowledge.map_client import (
    ElementRule,
    Feature,
    ForbiddenRules,
    MapPage,
    PlaybookSummary,
    ProductMap,
    RequestRule,
    UrlRule,
)

SESSION_PATH = "/internal/v1/worker/session"
TIMEOUT_S = 2.0
MAX_BODY_BYTES = 2 * 1024 * 1024


class _Model(BaseModel):
    model_config = ConfigDict(frozen=True, extra="ignore")


class SessionInfo(_Model):
    id: UUID
    channel: str
    language: str
    status: str


class AppInfo(_Model):
    id: UUID
    name: str
    base_url: str
    url_allowlist: tuple[str, ...]
    login_method: str
    login_url_globs: tuple[str, ...] = ()
    home_marker: str = ""
    reset_method: str = "none"
    reset_hook_url: str | None = None
    viewport_width: int = 1280
    viewport_height: int = 800
    zoom_percent: int = 100


class PageInfo(_Model):
    page_key: str
    url_pattern: str
    title: str = ""
    purpose: str = ""


class FeatureInfo(_Model):
    name: str
    description: str = ""
    talking_points: tuple[str, ...] | None = None
    page_keys: tuple[str, ...] = ()


class RuleInfo(_Model):
    id: UUID
    kind: str
    pattern: dict[str, Any]


class PlaybookInfo(_Model):
    id: UUID
    intent: str
    trigger_phrases: tuple[str, ...] = ()
    steps: tuple[dict[str, Any], ...] = ()
    success_check: dict[str, Any] | None = None
    params_schema: dict[str, Any] | None = None
    version: int = 1

    def to_playbook(self) -> Playbook:
        """The runnable form used by agent/playbooks.py."""
        return Playbook.model_validate(
            {
                "id": str(self.id),
                "intent": self.intent,
                "trigger_phrases": list(self.trigger_phrases),
                "steps": list(self.steps),
                "success_check": self.success_check,
                "params_schema": self.params_schema,
                "version": self.version,
            }
        )


class MapInfo(_Model):
    id: UUID
    version: int
    pages: tuple[PageInfo, ...] = ()
    features: tuple[FeatureInfo, ...] = ()
    forbidden_rules: tuple[RuleInfo, ...] = ()
    playbooks: tuple[PlaybookInfo, ...] = ()


class QualificationFieldInfo(_Model):
    key: str
    question: str
    required: bool = False


class MeetingSlidesOption(_Model):
    """Persona option "start meetings with slides N..M" (ADR 0032): 1-based and inclusive."""

    deck_id: UUID
    from_slide: int = Field(ge=1)
    to_slide: int = Field(ge=1)


class PersonaInfo(_Model):
    id: UUID
    name: str
    display_title: str = ""
    languages: tuple[str, ...] = ("en",)
    default_language: str = "en"
    tone: str = ""
    greeting: str | None = None
    booking_link: str | None = None
    max_minutes: int = 30
    qualification_fields: tuple[QualificationFieldInfo, ...] = ()
    voice: PersonaVoice = PersonaVoice()  # per-language TTS voices (ADR 0039)
    meeting_slides: MeetingSlidesOption | None = None
    # Tenant-set disclosure per language ({"en": "...", "hi": "..."}); meeting mode posts it on join.
    disclosure_text: dict[str, str] = Field(default_factory=dict)

    @field_validator("disclosure_text", mode="before")
    @classmethod
    def _valid_disclosure(cls, value: Any) -> dict[str, str]:
        """Tenant-authored JSON: non-string or blank entries are skipped (the localised default is used)."""
        if not isinstance(value, dict):
            return {}
        return {str(k): v.strip() for k, v in value.items() if isinstance(v, str) and v.strip()}

    @field_validator("qualification_fields", mode="before")
    @classmethod
    def _valid_fields(cls, value: Any) -> tuple[QualificationFieldInfo, ...]:
        """Tenant-authored JSON: malformed entries are skipped instead of failing the whole session."""
        if not isinstance(value, list | tuple):
            return ()
        fields: list[QualificationFieldInfo] = []
        for item in value:
            try:
                fields.append(QualificationFieldInfo.model_validate(item))
            except ValidationError:
                continue
        return tuple(fields)

    @field_validator("voice", mode="before")
    @classmethod
    def _valid_voice(cls, value: Any) -> PersonaVoice:
        """Tenant-authored JSON: a missing or malformed voice falls back to the default (catalog) voices."""
        if isinstance(value, PersonaVoice):
            return value
        if not isinstance(value, dict):
            return PersonaVoice()
        try:
            return PersonaVoice.model_validate(value)
        except ValidationError:
            return PersonaVoice()


class TenantInfo(_Model):
    name: str
    recording_enabled: bool = True


class SessionContext(_Model):
    session: SessionInfo
    app: AppInfo
    map: MapInfo
    persona: PersonaInfo
    tenant: TenantInfo

    def product_map(self) -> ProductMap:
        """The browser/guardrail view of the map; InvalidRulesError if any forbidden rule is malformed."""
        return ProductMap(
            app_name=self.app.name,
            base_url=self.app.base_url,
            url_allowlist=self.app.url_allowlist,
            login_url_globs=self.app.login_url_globs,
            home_marker=self.app.home_marker,
            viewport_width=self.app.viewport_width,
            viewport_height=self.app.viewport_height,
            pages=tuple(
                MapPage(key=p.page_key, url_pattern=p.url_pattern, title=p.title, purpose=p.purpose)
                for p in self.map.pages
            ),
            features=tuple(
                Feature(
                    name=f.name,
                    description=f.description,
                    talking_points=f.talking_points or (),
                    page_keys=f.page_keys,
                )
                for f in self.map.features
            ),
            playbooks=tuple(PlaybookSummary(id=str(p.id), intent=p.intent) for p in self.map.playbooks),
            forbidden=_rules(self.map.forbidden_rules),
        )


# Pattern keys per rule kind (allowed, required), as Core.Api validates them (ADR 0021, ADR 0047).
_RULE_SHAPES: dict[str, tuple[frozenset[str], frozenset[str]]] = {
    "element": (frozenset({"role", "name_regex", "testid"}), frozenset()),
    "url": (frozenset({"glob"}), frozenset({"glob"})),
    "request": (frozenset({"method", "url_glob"}), frozenset({"method", "url_glob"})),
}


@dataclass(frozen=True)
class RuleProblem:
    """A forbidden rule the worker cannot enforce exactly as written."""

    rule_id: str
    kind: str
    problem: str


class InvalidRulesError(ValueError):
    """Some forbidden rules cannot be parsed. The session must not start (fail closed, ADR 0047)."""

    def __init__(self, problems: tuple[RuleProblem, ...]) -> None:
        super().__init__(f"{len(problems)} forbidden rule(s) invalid")
        self.problems = problems


def _rule_problem(rule: RuleInfo) -> str | None:
    shape = _RULE_SHAPES.get(rule.kind)
    if shape is None:
        return "unknown rule kind"
    allowed, required = shape
    keys = set(rule.pattern)
    if not keys or not keys <= allowed or not required <= keys:
        return "pattern does not fit its kind"
    if any(not isinstance(v, str) or not v for v in rule.pattern.values()):
        return "pattern values must be non-empty strings"
    if "name_regex" in keys and compile_rule_regex(rule.pattern["name_regex"]) is None:
        return "name_regex does not compile"
    return None


def _rules(rules: tuple[RuleInfo, ...]) -> ForbiddenRules:
    """All rules or none: one rule that cannot be enforced as written raises InvalidRulesError."""
    problems = tuple(
        RuleProblem(str(rule.id), rule.kind[:40], problem)
        for rule in rules
        if (problem := _rule_problem(rule)) is not None
    )
    if problems:
        raise InvalidRulesError(problems)
    elements: list[ElementRule] = []
    urls: list[UrlRule] = []
    requests: list[RequestRule] = []
    for rule in rules:
        p, rid = rule.pattern, str(rule.id)
        if rule.kind == "element":
            elements.append(
                ElementRule(
                    id=rid, role=p.get("role"), name_regex=p.get("name_regex"), testid=p.get("testid")
                )
            )
        elif rule.kind == "url":
            urls.append(UrlRule(id=rid, glob=p["glob"]))
        else:
            requests.append(RequestRule(id=rid, method=p["method"], url_glob=p["url_glob"]))
    return ForbiddenRules(elements=tuple(elements), urls=tuple(urls), requests=tuple(requests))


class ContextError(RuntimeError):
    """The context could not be read; the message never contains the token."""


async def fetch_context(client: httpx.AsyncClient, core_api_url: str, worker_token: str) -> SessionContext:
    try:
        response = await client.get(
            core_api_url.rstrip("/") + SESSION_PATH,
            headers={"Authorization": f"Bearer {worker_token}"},
            timeout=TIMEOUT_S,
        )
    except httpx.HTTPError as exc:
        raise ContextError(f"core api unreachable: {type(exc).__name__}") from None
    if response.status_code != 200:
        raise ContextError(f"core api answered {response.status_code}")
    if len(response.content) > MAX_BODY_BYTES:
        raise ContextError("session context too large")
    try:
        return SessionContext.model_validate_json(response.content)
    except ValidationError:
        raise ContextError("session context malformed") from None
