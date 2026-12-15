"""Product map model used by the worker (subset needed by browser, guardrails and prompts).

Phase 0 loads the map from a JSON file; task 1.9 adds the Core.Api client and the documented import format.
"""

from __future__ import annotations

import json
import re
from pathlib import Path

from pydantic import BaseModel, ConfigDict, Field


class _Frozen(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class MapPage(_Frozen):
    key: str
    url_pattern: str = Field(description="Path pattern, `{id}` matches one path segment.")
    purpose: str = ""
    title: str = ""

    def specificity(self) -> int:
        """More literal characters = more specific pattern."""
        return len(re.sub(r"\{[^}]+\}", "", self.url_pattern))

    def matches(self, path: str) -> bool:
        pattern = "^" + re.sub(r"\\\{[^}]+\\\}", "[^/]+", re.escape(self.url_pattern)) + "/?$"
        return re.match(pattern, path) is not None


class Feature(_Frozen):
    name: str
    page_keys: tuple[str, ...] = ()
    description: str = ""
    talking_points: tuple[str, ...] = ()


class PlaybookSummary(_Frozen):
    id: str
    intent: str


class ElementRule(_Frozen):
    id: str
    role: str | None = None
    name_regex: str | None = None
    testid: str | None = None


class UrlRule(_Frozen):
    id: str
    glob: str


class RequestRule(_Frozen):
    id: str
    method: str
    url_glob: str


class ForbiddenRules(_Frozen):
    elements: tuple[ElementRule, ...] = ()
    urls: tuple[UrlRule, ...] = ()
    requests: tuple[RequestRule, ...] = ()
    never_press_exceptions: tuple[str, ...] = Field(
        default=(), description="Element names exempt from the heuristic."
    )


class ProductMap(_Frozen):
    app_name: str
    app_summary: str = ""
    base_url: str
    url_allowlist: tuple[str, ...]
    login_url_globs: tuple[str, ...] = ()
    home_marker: str = Field(
        default="", description="Accessible name of an element present on the home page."
    )
    viewport_width: int = 1280
    viewport_height: int = 800
    pages: tuple[MapPage, ...] = ()
    features: tuple[Feature, ...] = ()
    playbooks: tuple[PlaybookSummary, ...] = ()
    forbidden: ForbiddenRules = ForbiddenRules()
    sample_data: dict[str, str] = Field(default_factory=dict)

    def page_for(self, path: str) -> MapPage | None:
        matches = [p for p in self.pages if p.matches(path)]
        return max(matches, key=MapPage.specificity) if matches else None

    def page_by_key(self, key: str) -> MapPage | None:
        return next((p for p in self.pages if p.key == key), None)


def load_map(path: Path, base_url: str | None = None) -> ProductMap:
    """Load a map file; `{base_url}` placeholders are replaced when ``base_url`` is given (tests, spikes)."""
    raw = path.read_text(encoding="utf-8")
    if base_url is not None:
        raw = raw.replace("{base_url}", base_url.rstrip("/"))
    return ProductMap.model_validate(json.loads(raw))
