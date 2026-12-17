"""Explorer data models.

`ImportDocument` and its parts mirror `packages/contracts/schemas/api/product_map_import.json`
(ADR 0021, format version 1) so the draft map the explorer writes can be posted to
`POST /v1/apps/{id}/maps/import` as is. The
models are strict (`extra="forbid"`) like the schema; a unit test validates a draft against the schema itself.
"""

from __future__ import annotations

from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field

StepTool = Literal[
    "navigate", "click", "type_text", "select_option", "scroll", "hover", "highlight", "wait", "observe"
]
KEY_PATTERN = r"^[a-z0-9_]+(\.[a-z0-9_]+)*$"


class _Strict(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)


class ElementCheck(_Strict):
    role: str = Field(min_length=1, max_length=60)
    name: str = Field(min_length=1, max_length=200)
    state: Literal["selected", "checked", "expanded", "visible", "enabled"] | None = None


class Check(_Strict):
    """Exactly one of `url_glob` or `element` (the import format's `check`)."""

    url_glob: str | None = Field(default=None, min_length=1, max_length=500)
    element: ElementCheck | None = None

    def as_json(self) -> dict[str, Any]:
        return self.model_dump(mode="json", exclude_none=True)


class Step(_Strict):
    tool: StepTool
    args: dict[str, Any]
    narration: str | None = Field(default=None, max_length=500)
    expect: Check | None = None

    def as_json(self) -> dict[str, Any]:
        out: dict[str, Any] = {"tool": self.tool, "args": self.args}
        if self.narration is not None:
            out["narration"] = self.narration
        if self.expect is not None:
            out["expect"] = self.expect.as_json()
        return out


class KeyElement(_Strict):
    role: str = Field(min_length=1, max_length=60)
    name: str = Field(min_length=1, max_length=200)
    note: str | None = Field(default=None, max_length=500)


class DraftPage(_Strict):
    page_key: str = Field(pattern=KEY_PATTERN, max_length=120)
    url_pattern: str = Field(min_length=1, max_length=500)
    title: str = Field(min_length=1, max_length=200)
    purpose: str = Field(default="", max_length=2000)
    reach_steps: tuple[Step, ...] = Field(default=(), max_length=40)
    key_elements: tuple[KeyElement, ...] = Field(default=(), max_length=100)
    screenshot_ref: str | None = Field(default=None, max_length=500)


class DraftFeature(_Strict):
    name: str = Field(min_length=1, max_length=200)
    description: str = Field(default="", max_length=2000)
    talking_points: tuple[str, ...] = Field(default=(), max_length=50)
    page_keys: tuple[str, ...] = Field(min_length=1, max_length=50)
    audiences: tuple[str, ...] = Field(default=(), max_length=20)
    priority: int = Field(default=3, ge=1, le=5)


class DraftPlaybook(_Strict):
    key: str = Field(pattern=KEY_PATTERN, max_length=120)
    intent: str = Field(min_length=1, max_length=200)
    trigger_phrases: tuple[str, ...] = Field(min_length=3, max_length=50)
    steps: tuple[Step, ...] = Field(min_length=1, max_length=40)
    success_check: Check


class ImportDocument(_Strict):
    format_version: Literal[1] = 1
    notes: str | None = Field(default=None, max_length=2000)
    app_summary: str | None = Field(default=None, max_length=2000)
    login_url_globs: tuple[str, ...] = Field(default=(), max_length=20)
    home_marker: str | None = Field(default=None, max_length=200)
    pages: tuple[DraftPage, ...] = Field(min_length=1, max_length=500)
    features: tuple[DraftFeature, ...] = Field(default=(), max_length=500)
    playbooks: tuple[DraftPlaybook, ...] = Field(default=(), max_length=200)

    def as_json(self) -> dict[str, Any]:
        """JSON for `POST /v1/apps/{id}/maps/import` (no forbidden rules: the explorer proposes none)."""
        return {
            "format_version": self.format_version,
            "notes": self.notes,
            "app_summary": self.app_summary,
            "login_url_globs": list(self.login_url_globs),
            "home_marker": self.home_marker,
            "pages": [
                {
                    **p.model_dump(mode="json", exclude={"reach_steps", "key_elements"}),
                    "reach_steps": [s.as_json() for s in p.reach_steps],
                    "key_elements": [k.model_dump(mode="json", exclude_none=True) for k in p.key_elements],
                }
                for p in self.pages
            ],
            "features": [f.model_dump(mode="json") for f in self.features],
            "playbooks": [
                {
                    "key": b.key,
                    "intent": b.intent,
                    "trigger_phrases": list(b.trigger_phrases),
                    "steps": [s.as_json() for s in b.steps],
                    "success_check": b.success_check.as_json(),
                }
                for b in self.playbooks
            ],
        }


class PageSummary(_Strict):
    """Output of `explorer_page_summary` (05-prompts.md section 5), validated and bounded."""

    page_key: str
    title: str
    purpose: str = ""
    key_elements: tuple[KeyElement, ...] = ()
    feature_candidates: tuple[str, ...] = ()
    source: Literal["llm", "heuristic"] = "heuristic"


class ExploreProgress(_Strict):
    """What `GET /v1/jobs/{id}` shows while a job runs."""

    status: Literal["running", "summarizing", "succeeded", "failed"] = "running"
    pages_visited: int = 0
    patterns_found: int = 0
    pages_queued: int = 0
    elapsed_s: float = 0.0
    eta_seconds: int | None = None
    pages_per_hour: float | None = None
    max_pages: int = 300
