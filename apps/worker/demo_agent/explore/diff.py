"""Diff report: the explorer's draft against the published product map (task 3.1 item 2).

Pages are matched by normalised URL pattern (`{customer_id}` and `{id}` compare equal), features by name
(case-insensitive). Published playbooks that navigate to a page the explorer no longer found are listed as at
risk; the nightly replay (`replay.py`) is what confirms a breakage.
"""

from __future__ import annotations

from collections.abc import Mapping
from typing import Any

from pydantic import BaseModel, ConfigDict, Field

from demo_agent.explore.models import ImportDocument
from demo_agent.explore.patterns import normalize_pattern
from demo_agent.knowledge.map_client import ProductMap


class _Frozen(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class PublishedPage(_Frozen):
    page_key: str
    url_pattern: str
    title: str = ""


class PublishedPlaybook(_Frozen):
    key: str
    intent: str
    page_keys: tuple[str, ...] = ()


class PublishedMap(_Frozen):
    pages: tuple[PublishedPage, ...] = ()
    features: tuple[str, ...] = ()
    playbooks: tuple[PublishedPlaybook, ...] = ()


class PageRef(_Frozen):
    page_key: str
    url_pattern: str


class PageChange(_Frozen):
    url_pattern: str
    published_key: str
    draft_key: str
    published_title: str
    draft_title: str


class DiffReport(_Frozen):
    pages_added: tuple[PageRef, ...] = ()
    pages_removed: tuple[PageRef, ...] = ()
    pages_changed: tuple[PageChange, ...] = ()
    pages_unchanged: int = 0
    features_added: tuple[str, ...] = ()
    features_removed: tuple[str, ...] = ()
    playbooks_at_risk: tuple[str, ...] = Field(default=(), description="Published playbook keys.")

    @property
    def has_changes(self) -> bool:
        return bool(self.pages_added or self.pages_removed or self.pages_changed or self.playbooks_at_risk)

    def summary(self) -> str:
        return (
            f"{len(self.pages_added)} new, {len(self.pages_removed)} missing, "
            f"{len(self.pages_changed)} changed, "
            f"{self.pages_unchanged} unchanged pages; {len(self.features_added)} new and "
            f"{len(self.features_removed)} missing features; {len(self.playbooks_at_risk)} playbooks at risk."
        )


def _str(value: Any) -> str:
    return value if isinstance(value, str) else ""


def published_from_import(document: Mapping[str, Any]) -> PublishedMap:
    """Read an import/export document (ADR 0021) leniently: unknown or malformed entries are skipped."""
    pages = [
        PublishedPage(
            page_key=_str(p.get("page_key")),
            url_pattern=_str(p.get("url_pattern")),
            title=_str(p.get("title")),
        )
        for p in document.get("pages") or []
        if isinstance(p, dict) and _str(p.get("page_key")) and _str(p.get("url_pattern"))
    ]
    features = [_str(f.get("name")) for f in document.get("features") or [] if isinstance(f, dict)]
    playbooks: list[PublishedPlaybook] = []
    for b in document.get("playbooks") or []:
        if not isinstance(b, dict) or not _str(b.get("key")):
            continue
        keys = tuple(
            _str(s.get("args", {}).get("page_key"))
            for s in b.get("steps") or []
            if isinstance(s, dict) and s.get("tool") == "navigate" and isinstance(s.get("args"), dict)
        )
        playbooks.append(PublishedPlaybook(key=_str(b["key"]), intent=_str(b.get("intent")), page_keys=keys))
    return PublishedMap(
        pages=tuple(pages), features=tuple(f for f in features if f), playbooks=tuple(playbooks)
    )


def published_from_product_map(product_map: ProductMap) -> PublishedMap:
    """The worker's in-memory map (session context or Phase 0 file) as a diff baseline (no playbook steps)."""
    return PublishedMap(
        pages=tuple(
            PublishedPage(page_key=p.key, url_pattern=p.url_pattern, title=p.title) for p in product_map.pages
        ),
        features=tuple(f.name for f in product_map.features),
    )


def diff_maps(draft: ImportDocument, published: PublishedMap) -> DiffReport:
    draft_by_pattern = {normalize_pattern(p.url_pattern): p for p in draft.pages}
    pub_by_pattern = {normalize_pattern(p.url_pattern): p for p in published.pages}
    added = [
        PageRef(page_key=p.page_key, url_pattern=p.url_pattern)
        for pat, p in draft_by_pattern.items()
        if pat not in pub_by_pattern
    ]
    removed = [
        PageRef(page_key=p.page_key, url_pattern=p.url_pattern)
        for pat, p in pub_by_pattern.items()
        if pat not in draft_by_pattern
    ]
    changed: list[PageChange] = []
    unchanged = 0
    for pat, pub in pub_by_pattern.items():
        new = draft_by_pattern.get(pat)
        if new is None:
            continue
        if new.page_key != pub.page_key or (pub.title and new.title.lower() != pub.title.lower()):
            changed.append(
                PageChange(
                    url_pattern=pub.url_pattern,
                    published_key=pub.page_key,
                    draft_key=new.page_key,
                    published_title=pub.title,
                    draft_title=new.title,
                )
            )
        else:
            unchanged += 1
    draft_features = {f.name.lower(): f.name for f in draft.features}
    pub_features = {f.lower(): f for f in published.features}
    missing_keys = {r.page_key for r in removed}
    return DiffReport(
        pages_added=tuple(added),
        pages_removed=tuple(removed),
        pages_changed=tuple(changed),
        pages_unchanged=unchanged,
        features_added=tuple(v for k, v in draft_features.items() if k not in pub_features),
        features_removed=tuple(v for k, v in pub_features.items() if k not in draft_features),
        playbooks_at_risk=tuple(b.key for b in published.playbooks if missing_keys.intersection(b.page_keys)),
    )
