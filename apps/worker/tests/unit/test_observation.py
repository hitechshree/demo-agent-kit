from __future__ import annotations

from datetime import UTC, datetime
from pathlib import Path

from demo_agent.browser.guardrails import ActionTarget
from demo_agent.browser.observation import (
    MAX_ELEMENTS,
    RawElement,
    RawSnapshot,
    build,
    element_line,
    order_elements,
    relative_url,
    truncate_name,
)
from demo_agent.contracts import ElementState, LastAction, ObservedElement
from demo_agent.knowledge.map_client import load_map

MAP = load_map(
    Path(__file__).resolve().parents[2] / "demo_agent" / "spikes" / "fixture_map.json", "http://app.test"
)
NOW = datetime(2026, 12, 15, 9, 12, 44, tzinfo=UTC)


def raw(idx: int, role: str, name: str, x: float, y: float, **kw: object) -> RawElement:
    return RawElement.model_validate(
        {
            "idx": idx,
            "doc_index": idx,
            "role": role,
            "name": name,
            "bbox": (x, y, 80, 30),
            "in_viewport": True,
            **kw,
        }
    )


def never_blocked(_: ActionTarget) -> bool:
    return False


def test_spec_example_line_formats() -> None:
    combo = ObservedElement(
        id=13, role="combobox", name="Date range", value="Last 30 days", states=[ElementState.collapsed],
        in_viewport=True, bbox=[820, 88, 200, 32],
    )  # fmt: skip
    assert element_line(combo) == '[13] combobox "Date range" = "Last 30 days" (collapsed)'
    tab = ObservedElement(
        id=14,
        role="tab",
        name="By region",
        states=[ElementState.selected],
        in_viewport=True,
        bbox=[0, 0, 1, 1],
    )
    assert element_line(tab) == '[14] tab "By region" (selected)'
    table = ObservedElement(
        id=3, role="table", name="Revenue", states=[], in_viewport=True, bbox=[0, 0, 1, 1], rows=5,
        headers=["Rep", "Last 7 days", "Last 30 days"],
    )  # fmt: skip
    assert element_line(table) == '[3] table "Revenue" rows=5 headers="Rep | Last 7 days | Last 30 days"'


def test_reading_order_dialog_first_row_tolerance_then_offscreen() -> None:
    items = [
        raw(0, "button", "Right", 300, 104),
        raw(1, "button", "Left", 10, 100),  # same row as "Right" within 8 px
        raw(2, "heading", "Below", 10, 200),
        raw(3, "button", "Close", 50, 50, in_dialog=True),
        raw(4, "link", "Footer", 10, 2000, in_viewport=False),
    ]
    assert [e.name for e in order_elements(items)] == ["Close", "Left", "Right", "Below", "Footer"]


def test_build_caps_at_80_and_marks_truncated_and_blocked() -> None:
    items = [raw(i, "link", f"Item {i}", 10, i * 40) for i in range(100)]
    items.append(raw(100, "button", "Delete account", 10, -50, in_viewport=False))
    snap = RawSnapshot(url="http://app.test/customers?q=a", title="Customers", scroll_y=0, scroll_max_y=900,
                       items=tuple(items))  # fmt: skip
    built = build(snap, MAP, lambda t: "Delete" in t.name, generation=3, now=NOW)
    assert len(built.observation.elements) == MAX_ELEMENTS
    assert built.observation.truncated
    assert built.observation.page_key == "customers.list"
    assert built.text.endswith("(truncated: only the first 80 elements are listed; scroll to see more)")
    assert built.refs[1].generation == 3


def test_build_text_matches_spec_layout() -> None:
    snap = RawSnapshot(
        url="http://app.test/reports",
        title="Reports",
        scroll_y=0,
        scroll_max_y=1240,
        dialogs=(),
        items=(
            raw(0, "heading", "Reports", 10, 20),
            raw(1, "combobox", "Date range", 10, 60, value="Last 30 days", states=("collapsed",)),
            raw(2, "link", "Export", 300, 60),
            raw(3, "tab", "By rep", 10, 100, states=("selected", "bogus")),
            raw(4, "button", "Delete account", 10, 140),
        ),
    )
    last = LastAction(
        tool="click", args={"element_id": 15}, ok=True, message='Clicked "By rep".', page_changed=False
    )
    built = build(snap, MAP, lambda t: t.name == "Delete account", 1, last_action=last, now=NOW)
    assert built.text == "\n".join(
        [
            "URL: /reports   TITLE: Reports",
            'PAGE: reports.revenue - "Revenue by region and by rep"',
            "SCROLL: 0/1240",
            "ELEMENTS:",
            '[1] heading "Reports"',
            '[2] combobox "Date range" = "Last 30 days" (collapsed)',
            '[3] link "Export"',
            '[4] tab "By rep" (selected)',
            '[5] button "Delete account" [blocked]',
            'LAST ACTION: click(element_id=15) -> ok "Clicked "By rep"." page_changed=false',
        ]
    )


def test_unknown_page_and_dialogs() -> None:
    snap = RawSnapshot(url="http://app.test/nowhere/x/y", title="?", scroll_y=-5, scroll_max_y=0,
                       dialogs=("Details",), items=())  # fmt: skip
    text = build(snap, MAP, never_blocked, 1, now=NOW).text
    assert "PAGE: unknown" in text
    assert 'DIALOGS: "Details"' in text
    assert "SCROLL: 0/0" in text


def test_most_specific_page_wins() -> None:
    assert MAP.page_for("/invoices/new") is not None
    assert MAP.page_for("/invoices/new").key == "invoices.new"  # type: ignore[union-attr]
    assert MAP.page_for("/invoices/1003").key == "invoices.detail"  # type: ignore[union-attr]
    assert MAP.page_for("/customers/").key == "customers.list"  # type: ignore[union-attr]


def test_helpers() -> None:
    assert truncate_name("x" * 81) == "x" * 80 + "..."
    assert relative_url("https://a.test") == "/"
    assert relative_url("https://a.test/p?q=1#f") == "/p?q=1"
    ref = build(
        RawSnapshot(url="http://app.test/", title="t", scroll_y=0, scroll_max_y=0,
                    items=(raw(0, "link", "Billing", 1, 1, href="http://app.test/settings/billing"),)),
        MAP, never_blocked, 1, now=NOW,
    ).refs[1]  # fmt: skip
    assert ref.target().href == "http://app.test/settings/billing"
