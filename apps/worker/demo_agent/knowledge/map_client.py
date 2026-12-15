"""Product map model used by the worker (subset needed by browser, guardrails and prompts).

`load_map` reads two file formats: the Phase 0 worker format (this module's `ProductMap` as JSON) and the
product map import/export format v1 of Core.Api (packages/contracts/schemas/api/product_map_import.json,
documented in docs/runbooks/product-map-format.md, ADR 0021), which `from_import_document` converts.
"""

from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, JsonValue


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


BASE_URL_PLACEHOLDER = "{base_url}"


class _Import(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class ImportApp(_Import):
    name: str | None = None
    base_url: str | None = None
    url_allowlist: tuple[str, ...] | None = None


class ImportPage(_Import):
    page_key: str
    url_pattern: str
    title: str
    purpose: str = ""
    reach_steps: tuple[JsonValue, ...] = ()
    key_elements: tuple[JsonValue, ...] = ()
    screenshot_ref: str | None = None


class ImportFeature(_Import):
    name: str
    description: str = ""
    talking_points: tuple[str, ...] = ()
    page_keys: tuple[str, ...]
    audiences: tuple[str, ...] = ()
    priority: int = 3


class ImportRulePattern(_Import):
    glob: str | None = None
    role: str | None = None
    name_regex: str | None = None
    testid: str | None = None
    method: str | None = None
    url_glob: str | None = None


class ImportForbiddenRule(_Import):
    kind: Literal["url", "element", "request"]
    pattern: ImportRulePattern
    reason: str
    enabled: bool = True


class ImportPlaybook(_Import):
    key: str
    intent: str
    trigger_phrases: tuple[str, ...]
    steps: tuple[JsonValue, ...]
    params_schema: dict[str, JsonValue] | None = None
    success_check: dict[str, JsonValue]


class MapImportDocument(_Import):
    """The import/export format v1 (the JSON Schema is the contract; this is its typed view)."""

    format_version: Literal[1]
    app: ImportApp | None = None
    notes: str | None = None
    app_summary: str | None = None
    login_url_globs: tuple[str, ...] = ()
    home_marker: str | None = None
    pages: tuple[ImportPage, ...] = Field(min_length=1)
    features: tuple[ImportFeature, ...] = ()
    forbidden_rules: tuple[ImportForbiddenRule, ...] = ()
    playbooks: tuple[ImportPlaybook, ...] = ()
    sample_data: dict[str, str] = Field(default_factory=dict)


def _forbidden(rules: tuple[ImportForbiddenRule, ...]) -> ForbiddenRules:
    """Enabled rules only; ids are positional (`fr-url-1`) because the format has none."""
    enabled = [r for r in rules if r.enabled]
    elements: list[ElementRule] = []
    urls: list[UrlRule] = []
    requests: list[RequestRule] = []
    for index, rule in enumerate(enabled, start=1):
        rid, p = f"fr-{rule.kind}-{index}", rule.pattern
        if rule.kind == "element":
            elements.append(ElementRule(id=rid, role=p.role, name_regex=p.name_regex, testid=p.testid))
        elif rule.kind == "url" and p.glob:
            urls.append(UrlRule(id=rid, glob=p.glob))
        elif rule.kind == "request" and p.method and p.url_glob:
            requests.append(RequestRule(id=rid, method=p.method, url_glob=p.url_glob))
        else:
            raise ValueError(f"forbidden rule {index} has a pattern that does not fit kind {rule.kind!r}")
    return ForbiddenRules(elements=tuple(elements), urls=tuple(urls), requests=tuple(requests))


def from_import_document(doc: MapImportDocument, base_url: str | None = None) -> ProductMap:
    """Convert the import format to the worker's map. App fields come from `app`, else from ``base_url``."""
    app = doc.app or ImportApp()
    resolved_base = (app.base_url or base_url or "").rstrip("/")
    if not resolved_base:
        raise ValueError("the import document has no app.base_url; pass base_url")
    return ProductMap(
        app_name=app.name or "Target app",
        app_summary=doc.app_summary or "",
        base_url=resolved_base,
        url_allowlist=app.url_allowlist or (f"{resolved_base}/**", resolved_base),
        login_url_globs=doc.login_url_globs,
        home_marker=doc.home_marker or "",
        pages=tuple(
            MapPage(key=p.page_key, url_pattern=p.url_pattern, purpose=p.purpose, title=p.title)
            for p in doc.pages
        ),
        features=tuple(
            Feature(
                name=f.name, page_keys=f.page_keys, description=f.description, talking_points=f.talking_points
            )
            for f in doc.features
        ),
        playbooks=tuple(PlaybookSummary(id=p.key, intent=p.intent) for p in doc.playbooks),
        forbidden=_forbidden(doc.forbidden_rules),
        sample_data=dict(doc.sample_data),
    )


def load_map(path: Path, base_url: str | None = None) -> ProductMap:
    """Load a map file in either format; `{base_url}` placeholders are replaced when ``base_url`` is given."""
    raw = path.read_text(encoding="utf-8")
    if base_url is not None:
        raw = raw.replace(BASE_URL_PLACEHOLDER, base_url.rstrip("/"))
    data = json.loads(raw)
    if isinstance(data, dict) and "format_version" in data:
        if BASE_URL_PLACEHOLDER in raw:
            raise ValueError(f"{path.name} uses {BASE_URL_PLACEHOLDER}; pass base_url")
        return from_import_document(MapImportDocument.model_validate(data), base_url)
    return ProductMap.model_validate(data)
