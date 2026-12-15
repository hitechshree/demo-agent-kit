"""Observation builder (04-worker.md section 4; text format in 01-contracts.md section 2).

The in-page collector (`collect.js`) returns raw elements; everything else here is pure Python so ordering,
capping, blocking and the exact text format are unit-tested with golden files.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

from pydantic import BaseModel, ConfigDict

from demo_agent.browser.guardrails import ActionTarget
from demo_agent.contracts import ElementState, LastAction, Observation, ObservedElement, ScrollPosition
from demo_agent.knowledge.map_client import ProductMap

MAX_ELEMENTS = 80
MAX_NAME_CHARS = 80
ROW_TOLERANCE_PX = 8
COLLECT_JS = (Path(__file__).parent / "collect.js").read_text(encoding="utf-8")


class RawElement(BaseModel):
    """One element as returned by collect.js."""

    model_config = ConfigDict(frozen=True, extra="ignore")

    idx: int
    doc_index: int
    role: str
    name: str
    value: str | None = None
    states: tuple[str, ...] = ()
    bbox: tuple[float, float, float, float]
    in_viewport: bool
    in_dialog: bool = False
    testid: str | None = None
    href: str | None = None
    input_type: str | None = None
    autocomplete: str | None = None
    form_submit_name: str | None = None
    form_submit_testid: str | None = None
    alt_names: tuple[str, ...] = ()
    target_blank: bool = False
    download: bool = False
    rows: int | None = None
    headers: tuple[str, ...] = ()


class RawSnapshot(BaseModel):
    model_config = ConfigDict(frozen=True, extra="ignore")

    url: str
    title: str
    scroll_y: int
    scroll_max_y: int
    dialogs: tuple[str, ...] = ()
    items: tuple[RawElement, ...] = ()


@dataclass(frozen=True)
class ElementRef:
    """Internal handle data for one observation id (never shown to the LLM)."""

    id: int
    raw: RawElement
    generation: int

    def target(self) -> ActionTarget:
        r = self.raw
        return ActionTarget(
            role=r.role,
            name=r.name,
            testid=r.testid,
            href=r.href,
            input_type=r.input_type,
            autocomplete=r.autocomplete,
            form_submit_name=r.form_submit_name,
            form_submit_testid=r.form_submit_testid,
            download=r.download,
            alt_names=r.alt_names,
        )


@dataclass(frozen=True)
class BuiltObservation:
    observation: Observation
    text: str
    refs: dict[int, ElementRef] = field(default_factory=dict)
    generation: int = 0


def order_elements(items: Sequence[RawElement]) -> list[RawElement]:
    """Dialogs first, then in-viewport in reading order (8 px row tolerance), then off-screen in DOM order."""
    dialog = sorted((e for e in items if e.in_dialog), key=lambda e: e.doc_index)
    rest = [e for e in items if not e.in_dialog]
    visible = sorted(
        (e for e in rest if e.in_viewport), key=lambda e: (round(e.bbox[1] / ROW_TOLERANCE_PX), e.bbox[0])
    )
    offscreen = sorted((e for e in rest if not e.in_viewport), key=lambda e: e.doc_index)
    return [*dialog, *visible, *offscreen]


def truncate_name(name: str) -> str:
    return name if len(name) <= MAX_NAME_CHARS else name[:MAX_NAME_CHARS] + "..."


def relative_url(url: str) -> str:
    parts = urlsplit(url)
    return (parts.path or "/") + (f"?{parts.query}" if parts.query else "")


def _states(raw: RawElement) -> list[ElementState]:
    allowed = {s.value for s in ElementState}
    return [ElementState(s) for s in raw.states if s in allowed]


def build(
    snapshot: RawSnapshot,
    product_map: ProductMap,
    is_blocked: Callable[[ActionTarget], bool],
    generation: int,
    last_action: LastAction | None = None,
    now: datetime | None = None,
) -> BuiltObservation:
    ordered = order_elements(snapshot.items)
    truncated = len(ordered) > MAX_ELEMENTS
    refs: dict[int, ElementRef] = {}
    elements: list[ObservedElement] = []
    for new_id, raw in enumerate(ordered[:MAX_ELEMENTS], start=1):
        ref = ElementRef(id=new_id, raw=raw, generation=generation)
        refs[new_id] = ref
        elements.append(
            ObservedElement(
                id=new_id,
                role=raw.role,
                name=truncate_name(raw.name),
                value=raw.value,
                states=_states(raw),
                in_viewport=raw.in_viewport,
                bbox=list(raw.bbox),
                blocked=is_blocked(ref.target()),
                rows=raw.rows,
                headers=list(raw.headers) if raw.role == "table" else None,
            )
        )
    path = relative_url(snapshot.url)
    page = product_map.page_for(urlsplit(snapshot.url).path or "/")
    observation = Observation(
        url=path,
        title=snapshot.title,
        page_key=page.key if page else None,
        page_purpose=page.purpose if page else None,
        elements=elements,
        truncated=truncated,
        scroll=ScrollPosition(y=max(0, snapshot.scroll_y), max_y=max(0, snapshot.scroll_max_y)),
        dialogs=list(snapshot.dialogs),
        last_action=last_action,
        screenshot_ref=None,
        observed_at=now or datetime.now(UTC),
    )
    return BuiltObservation(
        observation=observation, text=to_text(observation), refs=refs, generation=generation
    )


def _quote(text: str) -> str:
    return f'"{text}"'


def element_line(e: ObservedElement) -> str:
    line = f"[{e.id}] {e.role} {_quote(e.name)}"
    if e.value is not None:
        line += f" = {_quote(e.value)}"
    if e.role == "table":
        line += f" rows={e.rows or 0}"
        if e.headers:
            line += f' headers="{" | ".join(e.headers)}"'
    if e.states:
        line += f" ({', '.join(s.value for s in e.states)})"
    if e.blocked:
        line += " [blocked]"
    return line


def _format_args(args: dict[str, Any]) -> str:
    return ", ".join(f"{k}={v!r}" if isinstance(v, str) else f"{k}={v}" for k, v in args.items())


def to_text(obs: Observation) -> str:
    lines = [f"URL: {obs.url}   TITLE: {obs.title}"]
    lines.append(f'PAGE: {obs.page_key} - "{obs.page_purpose or ""}"' if obs.page_key else "PAGE: unknown")
    lines.append(f"SCROLL: {obs.scroll.y}/{obs.scroll.max_y}")
    if obs.dialogs:
        lines.append("DIALOGS: " + ", ".join(_quote(d) for d in obs.dialogs))
    lines.append("ELEMENTS:")
    lines.extend(element_line(e) for e in obs.elements)
    if obs.truncated:
        lines.append(f"(truncated: only the first {MAX_ELEMENTS} elements are listed; scroll to see more)")
    if obs.last_action is not None:
        a = obs.last_action
        status = "ok" if a.ok else "failed"
        lines.append(
            f"LAST ACTION: {a.tool}({_format_args(a.args)}) -> {status} {_quote(a.message)} "
            f"page_changed={str(a.page_changed).lower()}"
        )
    return "\n".join(lines)
