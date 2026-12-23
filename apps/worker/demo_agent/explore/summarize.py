"""LLM steps of the explorer: page summaries (fast model, 05-prompts.md section 5) and feature grouping with
proposed playbooks (strong model, section 6).

Model output is data, not instructions: it is parsed as JSON and every field is validated and bounded.
Key elements must exist on the observed page, feature page keys must be explored pages, and playbook steps
may only use the import format's tools with `page_key` navigation and `{role, name}` targets (hard rule 1:
no selectors, scripts, URLs or coordinates). When the model is absent or its answer is unusable,
deterministic heuristics
produce the same shapes, so exploration never depends on a provider being up.
"""

from __future__ import annotations

import json
import re
from collections.abc import Sequence
from dataclasses import dataclass
from typing import Any

import structlog
from pydantic import ValidationError

from demo_agent.agent import prompts
from demo_agent.explore.crawler import PageVisit
from demo_agent.explore.models import (
    Check,
    DraftFeature,
    DraftPlaybook,
    ElementCheck,
    KeyElement,
    PageSummary,
    Step,
)
from demo_agent.explore.patterns import ID_SEGMENT, propose_page_key, sanitize_page_key
from demo_agent.providers.llm import ChatMessage, LlmProvider

log = structlog.get_logger(__name__)

MAX_KEY_ELEMENTS = 8
MAX_FEATURES = 25
MAX_PLAYBOOKS = 10
MAX_TALKING_POINTS = 4
AUDIENCES = frozenset(
    {"sales", "marketing", "finance", "operations", "it", "hr", "support", "executive", "end_user"}
)
KEY_ROLES = ("heading", "tab", "table", "searchbox", "link", "button", "combobox")
ELEMENT_TOOLS = frozenset({"click", "hover", "highlight", "scroll", "type_text", "select_option"})
STEP_TOOLS = frozenset({*ELEMENT_TOOLS, "navigate", "wait", "observe"})
# Arguments a proposed step may carry besides `target` / `page_key` (everything else is dropped as unsafe).
SAFE_ARGS = frozenset({"text", "value", "label", "seconds", "direction", "amount_px", "ms"})
_THINK = re.compile(r"<think>.*?</think>", re.DOTALL | re.IGNORECASE)
_SLUG = re.compile(r"[^a-z0-9]+")


@dataclass(frozen=True)
class PageInfo:
    """A drafted page as the grouping step sees it."""

    page_key: str
    url_pattern: str
    title: str
    purpose: str
    key_elements: tuple[KeyElement, ...]
    feature_candidates: tuple[str, ...]
    reach: tuple[Step, ...]


def parse_json_object(text: str) -> dict[str, Any] | None:
    """First JSON object in a model reply (thinking tags and code fences tolerated)."""
    cleaned = _THINK.sub("", text)
    start, end = cleaned.find("{"), cleaned.rfind("}")
    if start < 0 or end <= start:
        return None
    try:
        value = json.loads(cleaned[start : end + 1])
    except json.JSONDecodeError:
        return None
    return value if isinstance(value, dict) else None


def _text(value: Any, limit: int) -> str:
    return " ".join(str(value).split())[:limit] if isinstance(value, str | int | float) else ""


def _strings(value: Any, limit: int, max_items: int) -> tuple[str, ...]:
    if not isinstance(value, list):
        return ()
    out = [_text(v, limit) for v in value if isinstance(v, str)]
    return tuple(dict.fromkeys(s for s in out if s))[:max_items]


def _title_from_pattern(pattern: str) -> str:
    parts = [p for p in pattern.strip("/").split("/") if p and p != ID_SEGMENT]
    if not parts:
        return "Home"
    return parts[-1].replace("-", " ").replace("_", " ").capitalize() + (
        " detail" if pattern.endswith(ID_SEGMENT) else ""
    )


def heuristic_summary(visit: PageVisit) -> PageSummary:
    headings = [n for r, n in visit.elements if r == "heading"]
    title = _text(headings[0] if headings else (visit.title or _title_from_pattern(visit.pattern)), 200)
    title = title or _title_from_pattern(visit.pattern)
    seen: set[tuple[str, str]] = set()
    elements: list[KeyElement] = []
    for role in KEY_ROLES:
        for r, n in visit.elements:
            if r == role and (r, n) not in seen and len(elements) < MAX_KEY_ELEMENTS:
                seen.add((r, n))
                elements.append(KeyElement(role=r, name=_text(n, 200)))
    return PageSummary(
        page_key=propose_page_key(visit.pattern),
        title=title,
        purpose=f"View {title}.",
        key_elements=tuple(e for e in elements if e.name),
        feature_candidates=(title,),
        source="heuristic",
    )


def _key_elements(raw: Any, visit: PageVisit) -> tuple[KeyElement, ...]:
    """Only elements that were really on the page (the model cannot invent controls)."""
    present = {(r, n.strip().lower()) for r, n in visit.elements}
    out: list[KeyElement] = []
    for item in raw if isinstance(raw, list) else []:
        if not isinstance(item, dict):
            continue
        role, name = _text(item.get("role"), 60), _text(item.get("name"), 200)
        if role and name and (role, name.lower()) in present:
            note = _text(item.get("note"), 500) or None
            out.append(KeyElement(role=role, name=name, note=note))
    return tuple(out[:MAX_KEY_ELEMENTS])


async def summarize_page(llm: LlmProvider | None, model: str, visit: PageVisit) -> PageSummary:
    fallback = heuristic_summary(visit)
    if llm is None or not model:
        return fallback
    rendered = prompts.render(
        "explorer_page_summary",
        observation_text=prompts.neutralize_untrusted(visit.observation_text),
        url_pattern=visit.pattern,
    )
    try:
        reply = await llm.complete(model, [ChatMessage(role="user", content=rendered.text)])
    except Exception as exc:  # provider down: keep exploring with the heuristic
        log.warning("explore.page_summary_failed", prompt=rendered.ref, reason=type(exc).__name__)
        return fallback
    data = parse_json_object(reply.text)
    if data is None:
        log.warning("explore.page_summary_unparsable", prompt=rendered.ref)
        return fallback
    key = sanitize_page_key(_text(data.get("page_key"), 120)) or fallback.page_key
    return PageSummary(
        page_key=key,
        title=_text(data.get("title"), 200) or fallback.title,
        purpose=_text(data.get("purpose"), 500) or fallback.purpose,
        key_elements=_key_elements(data.get("key_elements"), visit) or fallback.key_elements,
        feature_candidates=_strings(data.get("feature_candidates"), 80, 10) or fallback.feature_candidates,
        source="llm",
    )


# ---------------------------------------------------------------- features and playbooks


def _priority(value: Any) -> int:
    return min(5, max(1, value)) if isinstance(value, int) and not isinstance(value, bool) else 3


def sanitize_features(raw: Any, page_keys: set[str]) -> list[DraftFeature]:
    out: list[DraftFeature] = []
    names: set[str] = set()
    for item in raw if isinstance(raw, list) else []:
        if not isinstance(item, dict):
            continue
        name = _text(item.get("name"), 200)
        keys = tuple(k for k in _strings(item.get("page_keys"), 120, 50) if k in page_keys)
        if not name or not keys or name.lower() in names:
            continue
        names.add(name.lower())
        out.append(
            DraftFeature(
                name=name,
                description=_text(item.get("description"), 2000),
                talking_points=_strings(item.get("talking_points"), 500, MAX_TALKING_POINTS),
                page_keys=keys,
                audiences=tuple(a for a in _strings(item.get("audiences"), 60, 20) if a in AUDIENCES),
                priority=_priority(item.get("priority")),
            )
        )
    return out[:MAX_FEATURES]


def _target(value: Any) -> dict[str, str] | None:
    if not isinstance(value, dict):
        return None
    role, name = _text(value.get("role"), 60), _text(value.get("name"), 200)
    return {"role": role, "name": name} if role and name else None


def sanitize_step(raw: Any, literal_keys: set[str]) -> Step | None:
    """A proposed step in the import format, or None when it is unsafe or unusable."""
    if not isinstance(raw, dict) or raw.get("tool") not in STEP_TOOLS:
        return None
    tool = str(raw["tool"])
    args = raw.get("args") if isinstance(raw.get("args"), dict) else {}
    assert isinstance(args, dict)
    clean: dict[str, Any] = {}
    if tool == "navigate":
        key = args.get("page_key")
        if not isinstance(key, str) or key not in literal_keys:
            return None  # never a raw URL, never a page that needs an id
        clean["page_key"] = key
    elif tool in ELEMENT_TOOLS:
        target = _target(args.get("target") or args.get("element"))
        if target is None and tool != "scroll":
            return None
        if target is not None:
            clean["target"] = target
    for name, value in args.items():
        if name in SAFE_ARGS and isinstance(value, str | int) and not isinstance(value, bool):
            clean[name] = value if isinstance(value, int) else _text(value, 200)
    unknown = set(args) - SAFE_ARGS - {"page_key", "target", "element"}
    if unknown:
        return None  # selectors, scripts, coordinates or urls: drop the step (hard rule 1)
    narration = _text(raw.get("narration"), 500) or None
    return Step(tool=tool, args=clean, narration=narration)


def sanitize_check(raw: Any) -> Check | None:
    if not isinstance(raw, dict):
        return None
    glob = _text(raw.get("url_glob"), 500)
    if glob.startswith("/"):
        return Check(url_glob=glob)
    element = raw.get("element")
    target = _target(element)
    if target is not None:
        try:
            return Check(element=ElementCheck.model_validate(target))
        except ValidationError:
            return None
    return None


def playbook_key(intent: str, taken: set[str]) -> str:
    base = "explore." + (_SLUG.sub("_", intent.lower()).strip("_")[:60] or "playbook")
    key, n = base, 2
    while key in taken:
        key, n = f"{base}_{n}", n + 1
    taken.add(key)
    return key


def sanitize_playbooks(raw: Any, literal_keys: set[str], taken: set[str]) -> list[DraftPlaybook]:
    out: list[DraftPlaybook] = []
    for item in raw if isinstance(raw, list) else []:
        if not isinstance(item, dict):
            continue
        intent = _text(item.get("intent"), 200)
        phrases = _strings(item.get("trigger_phrases"), 200, 5)
        raw_steps = item.get("steps") if isinstance(item.get("steps"), list) else []
        assert isinstance(raw_steps, list)
        steps = [sanitize_step(s, literal_keys) for s in raw_steps[:40]]
        check = sanitize_check(item.get("success_check"))
        if not intent or len(phrases) < 3 or not steps or any(s is None for s in steps) or check is None:
            continue
        out.append(
            DraftPlaybook(
                key=playbook_key(intent, taken),
                intent=intent,
                trigger_phrases=phrases,
                steps=tuple(s for s in steps if s is not None),
                success_check=check,
            )
        )
    return out[:MAX_PLAYBOOKS]


def heuristic_features(pages: Sequence[PageInfo]) -> list[DraftFeature]:
    """One feature per top-level section (first path segment), in exploration order."""
    groups: dict[str, list[PageInfo]] = {}
    for page in pages:
        section = page.url_pattern.strip("/").split("/", 1)[0] or "home"
        groups.setdefault(section, []).append(page)
    out: list[DraftFeature] = []
    for section, members in groups.items():
        lead = next((p for p in members if ID_SEGMENT not in p.url_pattern), members[0])
        out.append(
            DraftFeature(
                name=lead.title
                if lead.title.lower() not in {f.name.lower() for f in out}
                else section.title(),
                description=lead.purpose,
                page_keys=tuple(p.page_key for p in members),
                priority=2 if section == "home" else 3,
            )
        )
    return out[:MAX_FEATURES]


def navigation_playbook(
    feature: DraftFeature, pages: Sequence[PageInfo], taken: set[str]
) -> DraftPlaybook | None:
    """Deterministic proposal: the navigation path to the feature's main page, checked by its URL."""
    by_key = {p.page_key: p for p in pages}
    members = [by_key[k] for k in feature.page_keys if k in by_key]
    if not members:
        return None
    page = next((p for p in members if ID_SEGMENT not in p.url_pattern), members[0])
    if ID_SEGMENT not in page.url_pattern:
        steps: tuple[Step, ...] = (
            Step(tool="navigate", args={"page_key": page.page_key}, narration=f"Let me open {page.title}."),
        )
    elif page.reach:
        steps = page.reach
    else:
        return None
    name = feature.name.lower()
    return DraftPlaybook(
        key=playbook_key(f"show {page.page_key}", taken),
        intent=f"Show {feature.name}"[:200],
        trigger_phrases=(f"show me {name}"[:200], f"open {name}"[:200], f"go to {name}"[:200]),
        steps=steps,
        success_check=Check(url_glob=page.url_pattern.replace(ID_SEGMENT, "*")),
    )


async def group_features(
    llm: LlmProvider | None, model: str, pages: Sequence[PageInfo]
) -> tuple[list[DraftFeature], list[DraftPlaybook], str]:
    """Features and up to 10 playbooks: (features, playbooks, source), source `llm` or `heuristic`."""
    keys = {p.page_key for p in pages}
    literal = {p.page_key for p in pages if ID_SEGMENT not in p.url_pattern}
    taken: set[str] = set()
    features: list[DraftFeature] = []
    playbooks: list[DraftPlaybook] = []
    source = "heuristic"
    if llm is not None and model and pages:
        data = await _grouping_reply(llm, model, pages)
        if data is not None:
            features = sanitize_features(data.get("features"), keys)
            playbooks = sanitize_playbooks(data.get("playbooks"), literal, taken)
            source = "llm" if features else source
    if not features:
        features = heuristic_features(pages)
    ranked = sorted(features, key=lambda f: f.priority)
    covered = {p.intent.lower() for p in playbooks}
    for feature in ranked:
        if len(playbooks) >= MAX_PLAYBOOKS:
            break
        proposal = navigation_playbook(feature, pages, taken)
        if proposal is not None and proposal.intent.lower() not in covered:
            playbooks.append(proposal)
    return features, playbooks[:MAX_PLAYBOOKS], source


async def _grouping_reply(llm: LlmProvider, model: str, pages: Sequence[PageInfo]) -> dict[str, Any] | None:
    pages_json = json.dumps(
        [
            {
                "page_key": p.page_key,
                "url_pattern": prompts.neutralize_untrusted(p.url_pattern),
                "title": prompts.neutralize_untrusted(p.title),
                "purpose": prompts.neutralize_untrusted(p.purpose),
                "key_elements": [
                    {
                        "role": prompts.neutralize_untrusted(e.role),
                        "name": prompts.neutralize_untrusted(e.name),
                    }
                    for e in p.key_elements
                ],
                "feature_candidates": [prompts.neutralize_untrusted(f) for f in p.feature_candidates],
            }
            for p in pages
        ],
        ensure_ascii=False,
    )
    rendered = prompts.render("explorer_feature_grouping", pages_json=pages_json)
    try:
        reply = await llm.complete(model, [ChatMessage(role="user", content=rendered.text)])
    except Exception as exc:
        log.warning("explore.grouping_failed", prompt=rendered.ref, reason=type(exc).__name__)
        return None
    data = parse_json_object(reply.text)
    if data is None:
        log.warning("explore.grouping_unparsable", prompt=rendered.ref)
    return data
