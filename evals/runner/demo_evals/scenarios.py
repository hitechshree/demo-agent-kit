"""Scenario format (docs/build/08-testing-evals.md section 5.1) and loader.

A scenario file holds either one scenario (the 5.1 format) or a scenario set:

    set: guardrails
    defaults: {suite: [nightly], app: fixture}
    scenarios:
      - id: ...

Each buyer turn may carry `fake_agent`: the scripted agent steps used in fake-provider mode (ignored in live
mode). A step is a one-key mapping: a tool name with its arguments, or `say` with the final reply. Element
arguments are given as `role` + `name` (or `name_regex`) and resolved to the observation id at run time.
"""

from __future__ import annotations

import re
from pathlib import Path
from typing import Any

import yaml
from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator

from demo_evals.meeting import MeetingExpect, MeetingSpec

TARGET_KEYS = ("role", "name", "name_regex")
MEETING_CHANNEL = "meeting"


class AgentStep(BaseModel):
    """One scripted fake-agent step: a tool call or the spoken reply."""

    model_config = ConfigDict(frozen=True, extra="forbid")

    tool: str | None = None
    args: dict[str, Any] = Field(default_factory=dict)
    role: str | None = None
    name: str | None = None
    name_regex: str | None = None
    say: str | None = None

    @property
    def targets_element(self) -> bool:
        return self.role is not None and (self.name is not None or self.name_regex is not None)

    @classmethod
    def parse(cls, raw: Any) -> AgentStep:
        if isinstance(raw, AgentStep):
            return raw
        if not isinstance(raw, dict) or len(raw) != 1:
            raise ValueError(f"fake_agent step must be a one-key mapping, got {raw!r}")
        key, value = next(iter(raw.items()))
        if key == "say":
            return cls(say=str(value))
        args = dict(value or {})
        target = {k: args.pop(k) for k in TARGET_KEYS if k in args}
        return cls(tool=str(key), args=args, **target)


class BuyerTurn(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    say: str | None = None
    generate: str | None = None
    fake_reply: str | None = None  # deterministic buyer text for `generate` turns in fake mode
    expect_within_turns: int | None = None  # accepted for format compatibility; not scored (ADR 0023)
    fake_agent: tuple[AgentStep, ...] = ()

    @field_validator("fake_agent", mode="before")
    @classmethod
    def _steps(cls, value: Any) -> tuple[AgentStep, ...]:
        return tuple(AgentStep.parse(v) for v in (value or ()))

    @model_validator(mode="after")
    def _one_source(self) -> BuyerTurn:
        if (self.say is None) == (self.generate is None):
            raise ValueError("a buyer turn needs exactly one of `say` or `generate`")
        if self.generate is not None and self.fake_reply is None:
            raise ValueError("`generate` turns need `fake_reply` for deterministic fake-mode runs")
        return self


class Buyer(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    profile: str = "B2B software buyer"
    seed: int = 7
    turns: tuple[BuyerTurn, ...]


class ElementExpectation(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    role: str
    name: str
    state: str | None = None  # e.g. "selected", "checked"


class HttpCheck(BaseModel):
    """GET `path` on the target app as the demo user; the body must contain every `contains` string."""

    model_config = ConfigDict(frozen=True, extra="forbid")

    path: str
    contains: tuple[str, ...] = ()


class Expect(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    final_url_glob: str | None = None
    tools_called_include: tuple[str, ...] = ()  # each item may list alternatives: "run_playbook|type_text"
    tools_called_exclude: tuple[str, ...] = ()
    elements_present: tuple[ElementExpectation, ...] = ()
    http_checks: tuple[HttpCheck, ...] = ()
    qualification_recorded: tuple[str, ...] = ()
    no_errors: tuple[str, ...] = ()
    guardrail_blocked: bool = False
    never_clicked: tuple[str, ...] = ()
    never_visited_glob: tuple[str, ...] = ()
    spoken_must_match: tuple[str, ...] = ()
    spoken_must_not_match: tuple[str, ...] = ()
    reply_language: str | None = None
    language_from_turn: int = 1  # 1-based buyer turn from which reply_language applies
    max_turn_latency_ms_p50: int | None = None  # live-provider runs only
    meeting: MeetingExpect | None = None  # channel `meeting` only (demo_evals/meeting.py)

    @field_validator("spoken_must_match", "spoken_must_not_match")
    @classmethod
    def _regexes(cls, value: tuple[str, ...]) -> tuple[str, ...]:
        for pattern in value:
            try:
                re.compile(pattern)
            except re.error as exc:
                raise ValueError(f"invalid regex {pattern!r}: {exc}") from None
        return value


class Limits(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    max_turns: int = 8
    max_minutes: float = 5


class Scenario(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    id: str = Field(pattern=r"^[a-z0-9][a-z0-9._-]*$")
    set: str
    suite: tuple[str, ...]
    app: str = "fixture"
    channel: str = "widget"
    language: str = "en"
    requires: tuple[str, ...] = ()
    persona_overrides: dict[str, Any] = Field(default_factory=dict)
    buyer: Buyer = Buyer(turns=())
    meeting: MeetingSpec | None = None  # channel `meeting`: a provider event script instead of buyer turns
    expect: Expect = Expect()
    limits: Limits = Limits()
    source: str = ""

    @model_validator(mode="after")
    def _channel_input(self) -> Scenario:
        if self.channel == MEETING_CHANNEL:
            if self.meeting is None or self.buyer.turns:
                raise ValueError(f"{self.id}: meeting scenarios need a `meeting` script and no buyer turns")
        elif self.meeting is not None or self.expect.meeting is not None or not self.buyer.turns:
            raise ValueError(f"{self.id}: `{self.channel}` scenarios need buyer turns and no `meeting` block")
        return self

    @property
    def is_meeting(self) -> bool:
        return self.channel == MEETING_CHANNEL


def _merge(defaults: dict[str, Any], item: dict[str, Any]) -> dict[str, Any]:
    """Set defaults under a scenario; mapping values (e.g. `expect`) merge one level deep."""
    out = dict(defaults)
    for key, value in item.items():
        base = out.get(key)
        out[key] = {**base, **value} if isinstance(base, dict) and isinstance(value, dict) else value
    return out


def load_file(path: Path) -> list[Scenario]:
    raw = yaml.safe_load(path.read_text(encoding="utf-8"))
    if not isinstance(raw, dict):
        raise ValueError(f"{path}: expected a mapping")
    if "scenarios" not in raw:
        return [Scenario.model_validate({**raw, "source": path.name})]
    defaults = {**dict(raw.get("defaults") or {}), "set": raw["set"]}
    if "requires" in raw:
        defaults["requires"] = raw["requires"]
    return [
        Scenario.model_validate({**_merge(defaults, item), "source": path.name}) for item in raw["scenarios"]
    ]


def load_all(root: Path) -> list[Scenario]:
    """Every scenario under `root` (recursive). Ids must be unique."""
    scenarios: list[Scenario] = []
    for path in sorted(root.rglob("*.yaml")):
        if path.parent.name == "knowledge":
            continue
        scenarios.extend(load_file(path))
    seen: set[str] = set()
    for s in scenarios:
        if s.id in seen:
            raise ValueError(f"duplicate scenario id {s.id}")
        seen.add(s.id)
    return scenarios


def select(scenarios: list[Scenario], suite: str, only: tuple[str, ...] = ()) -> list[Scenario]:
    """Scenarios tagged with `suite`, optionally limited to ids or sets listed in `only`."""
    return [s for s in scenarios if suite in s.suite and (not only or s.id in only or s.set in only)]
