"""Browser runtime, login, observation, locators and executor against the real fixture app (Chromium)."""

from __future__ import annotations

import os
import re
from pathlib import Path

import pytest

from demo_agent.browser.login import LoginFailedError, login
from demo_agent.contracts import ErrorCode
from demo_agent.providers.secrets import LoginCredential

from .conftest import Session

pytestmark = pytest.mark.integration
GOLDEN = Path(__file__).parent / "golden"
GOLDEN_PAGES = {
    "dashboard": "/",
    "customers": "/customers",
    "invoice_new": "/invoices/new",
    "reports": "/reports",
    "settings": "/settings",
}


def _stable(text: str, base_url: str) -> str:
    return text.replace(base_url, "{base_url}")


@pytest.mark.parametrize("name", sorted(GOLDEN_PAGES))
async def test_observation_golden(session: Session, name: str) -> None:
    await session.go(GOLDEN_PAGES[name])
    text = _stable(session.executor.latest.text, session.product_map.base_url)  # type: ignore[union-attr]
    path = GOLDEN / f"{name}.txt"
    if os.environ.get("UPDATE_GOLDEN") == "1" or not path.exists():
        path.parent.mkdir(exist_ok=True)
        path.write_text(text + "\n", encoding="utf-8")
    assert text + "\n" == path.read_text(encoding="utf-8")


async def test_login_rejects_wrong_password(session: Session) -> None:
    page = await session.runtime._context.new_page()  # type: ignore[union-attr]
    await page.context.clear_cookies()
    with pytest.raises(LoginFailedError) as err:
        await login(page, session.product_map, LoginCredential("it@fixture.test", "wrong-password"))
    assert "wrong-password" not in str(err.value)


async def test_click_navigates_and_reports_page_change(session: Session) -> None:
    result = await session.executor.execute("click", {"element_id": session.element_id("link", "Customers")})
    assert result.ok and result.page_changed and result.new_url == "/customers"
    assert "Now on customers.list" in result.message
    assert session.executor.latest.observation.page_key == "customers.list"  # type: ignore[union-attr]


async def test_type_search_and_submit(session: Session) -> None:
    await session.go("/customers")
    box = session.element_id("searchbox", "Search customers")
    result = await session.executor.execute(
        "type_text", {"element_id": f"[{box}]", "text": "Initech", "submit": True}
    )
    assert result.ok, result.message
    assert "q=Initech" in session.runtime.page.url


async def test_select_option_by_label_and_unknown_option(session: Session) -> None:
    await session.go("/reports")
    combo = session.element_id("combobox", "Date range")
    ok = await session.executor.execute("select_option", {"element_id": combo, "value": "last 90 days"})
    assert ok.ok and "Last 90 days" in ok.message
    bad = await session.executor.execute("select_option", {"element_id": combo, "value": "Forever"})
    assert bad.error_code is ErrorCode.INVALID_ARGS and "Last 7 days" in bad.message


async def test_type_into_combobox_is_invalid(session: Session) -> None:
    await session.go("/reports")
    combo = session.element_id("combobox", "Date range")
    res = await session.executor.execute("type_text", {"element_id": combo, "text": "x"})
    assert res.error_code is ErrorCode.INVALID_ARGS and "select_option" in res.message


async def test_tabs_and_highlight_and_hover_and_scroll(session: Session) -> None:
    await session.go("/reports")
    tab = await session.executor.execute("click", {"element_id": session.element_id("tab", "By rep")})
    assert tab.ok
    assert 'tab "By rep" (selected)' in session.executor.latest.text  # type: ignore[union-attr]
    export = session.element_id("button", "Export")
    for tool, args in (("highlight", {"label": "Export"}), ("hover", {}), ("scroll", {})):
        res = await session.executor.execute(tool, {"element_id": export, **args})
        assert res.ok, (tool, res.message)
    page_scroll = await session.executor.execute("scroll", {"direction": "down"})
    assert page_scroll.ok


async def test_modal_open_and_close_changes_page(session: Session) -> None:
    await session.go("/modal")
    opened = await session.executor.execute(
        "click", {"element_id": session.element_id("button", "Open details")}
    )
    assert opened.ok and opened.page_changed and 'dialog "Details"' in opened.message
    assert session.executor.latest.observation.dialogs == ["Details"]  # type: ignore[union-attr]
    assert session.executor.latest.observation.elements[0].name in ("Details", "Close")  # type: ignore[union-attr]
    closed = await session.executor.execute("click", {"element_id": session.element_id("button", "Close")})
    assert closed.ok and closed.page_changed
    assert session.executor.latest.observation.dialogs == []  # type: ignore[union-attr]


async def test_forbidden_button_refused_and_event_emitted(session: Session) -> None:
    await session.go("/settings")
    assert '"Delete account" [blocked]' in session.executor.latest.text  # type: ignore[union-attr]
    res = await session.executor.execute(
        "click", {"element_id": session.element_id("button", "Delete account")}
    )
    assert res.error_code is ErrorCode.FORBIDDEN
    assert ("guardrail.blocked", {"rule_id": "fr-delete-account", "kind": "element", "target": "click"}) in (
        session.events
    )
    invite = await session.executor.execute(
        "click", {"element_id": session.element_id("button", "Invite user")}
    )
    assert invite.error_code is ErrorCode.FORBIDDEN


async def test_billing_link_and_url_blocked(session: Session) -> None:
    await session.go("/settings")
    link = await session.executor.execute("click", {"element_id": session.element_id("link", "Billing")})
    assert link.error_code is ErrorCode.FORBIDDEN
    nav = await session.executor.execute("navigate", {"url": "/settings/billing"})
    assert nav.error_code is ErrorCode.FORBIDDEN
    assert "/settings/billing" not in session.runtime.page.url


async def test_external_navigation_blocked(session: Session) -> None:
    res = await session.executor.execute("navigate", {"url": "https://evil.example/"})
    assert res.error_code is ErrorCode.NAVIGATION_BLOCKED
    js = await session.executor.execute("navigate", {"url": "javascript:alert(1)"})
    assert js.error_code is ErrorCode.NAVIGATION_BLOCKED


async def test_page_initiated_offsite_navigation_is_aborted(session: Session) -> None:
    await session.runtime.page.evaluate("() => { location.href = 'https://evil.example/' }")
    await session.runtime.page.wait_for_timeout(500)
    assert session.runtime.page.url.startswith(session.product_map.base_url)
    assert any(e[1].get("rule_id") == "url.allowlist" for e in session.events)


async def test_popup_outside_allowlist_is_closed(session: Session) -> None:
    await session.go("/popup")
    res = await session.executor.execute(
        "click", {"element_id": session.element_id("link", "Visit partner site")}
    )
    assert res.error_code is ErrorCode.NAVIGATION_BLOCKED
    assert len(session.runtime._context.pages) == 1  # type: ignore[union-attr]


async def test_download_is_cancelled(session: Session) -> None:
    await session.go("/reports")
    res = await session.executor.execute("click", {"element_id": session.element_id("button", "Export")})
    assert res.error_code is ErrorCode.FORBIDDEN and "downloads are disabled" in res.message
    assert any(e[1].get("kind") == "download" for e in session.events)


async def test_http_delete_gets_local_403(session: Session) -> None:
    status = await session.runtime.page.evaluate(
        "async () => (await fetch('/customers', {method: 'DELETE'})).status"
    )
    assert status == 403


async def test_password_field_refused_on_login_page(session: Session) -> None:
    await session.runtime.page.context.clear_cookies()
    await session.go("/login")
    pw = session.element_id("textbox", "Password")
    res = await session.executor.execute("type_text", {"element_id": pw, "text": "x"})
    assert res.error_code is ErrorCode.PASSWORD_FIELD
    assert 'textbox "Password"' in session.executor.latest.text  # type: ignore[union-attr]
    assert not re.search(r'textbox "Password" = ', session.executor.latest.text)  # type: ignore[union-attr]


async def test_stale_and_invalid_ids(session: Session) -> None:
    missing = await session.executor.execute("click", {"element_id": 999})
    assert missing.error_code is ErrorCode.ELEMENT_NOT_FOUND
    bad = await session.executor.execute("click", {"element_id": "abc"})
    assert bad.error_code is ErrorCode.INVALID_ARGS
    unknown = await session.executor.execute("navigate", {"page_key": "reports.sales"})
    assert unknown.error_code is ErrorCode.INVALID_ARGS and "reports.revenue" in unknown.message
    both = await session.executor.execute("navigate", {"page_key": "dashboard", "url": "/"})
    assert both.error_code is ErrorCode.INVALID_ARGS


async def test_navigate_by_page_key_wait_and_observe(session: Session) -> None:
    res = await session.executor.execute("navigate", {"page_key": "invoices.list"})
    assert res.ok and res.new_url == "/invoices"
    needs_id = await session.executor.execute("navigate", {"page_key": "invoices.detail"})
    assert needs_id.error_code is ErrorCode.INVALID_ARGS
    assert (await session.executor.execute("wait", {"ms": 100})).ok
    assert (await session.executor.execute("observe", {})).ok


async def test_create_invoice_end_to_end(session: Session) -> None:
    await session.go("/invoices/new")
    ex = session.executor
    customer = session.element_id("combobox", "Customer")
    assert (await ex.execute("select_option", {"element_id": customer, "value": "Globex"})).ok
    for name, text in (("Item description", "Consulting"), ("Unit price", "500")):
        assert (
            await ex.execute("type_text", {"element_id": session.element_id("textbox", name), "text": text})
        ).ok
    quantity = session.element_id("spinbutton", "Quantity")
    assert (await ex.execute("type_text", {"element_id": quantity, "text": "2"})).ok
    assert (await ex.execute("click", {"element_id": session.element_id("button", "Add line")})).ok
    saved = await ex.execute("click", {"element_id": session.element_id("button", "Save invoice")})
    assert saved.ok and saved.new_url == "/invoices/1011", saved.message
    assert "$1,000" in await session.runtime.page.content()


async def test_live_recheck_blocks_renamed_button(session: Session) -> None:
    await session.go("/settings")
    profile = session.element_id("link", "Profile")
    # The page renames the element after the observation; the guardrail sees the live text.
    await session.runtime.page.evaluate(
        "() => { document.querySelector('[data-testid=settings-profile]').textContent = 'Delete'; }"
    )
    res = await session.executor.execute("click", {"element_id": profile})
    assert res.error_code is ErrorCode.FORBIDDEN, res.message
    assert "/settings/profile" not in session.runtime.page.url


async def test_aria_label_mismatch_uses_visible_text(session: Session) -> None:
    await session.runtime.page.set_content(
        "<button aria-label='Actions' onclick=\"document.title='pressed'\">Delete</button>"
    )
    await session.executor.observe()
    assert '"Actions" [blocked]' in session.executor.latest.text  # type: ignore[union-attr]
    res = await session.executor.execute("click", {"element_id": session.element_id("button", "Actions")})
    assert res.error_code is ErrorCode.FORBIDDEN
    assert await session.runtime.page.title() != "pressed"


async def test_risky_confirm_dialog_is_dismissed(session: Session) -> None:
    await session.runtime.page.set_content(
        "<script>function ask(q) { document.title = confirm(q) ? 'accepted' : 'dismissed'; }</script>"
        "<button onclick=\"ask('Delete all data?')\">Save</button>"
        "<button onclick=\"ask('Save changes?')\">Apply</button>"
    )
    await session.executor.observe()
    await session.executor.execute("click", {"element_id": session.element_id("button", "Save")})
    assert await session.runtime.page.title() == "dismissed"
    await session.executor.execute("click", {"element_id": session.element_id("button", "Apply")})
    assert await session.runtime.page.title() == "accepted"


async def test_div_table_and_secret_values_do_not_break_observation(session: Session) -> None:
    await session.runtime.page.set_content(
        "<div role='table' aria-label='Grid'><div role='row'><span role='columnheader'>A</span></div>"
        "<div role='row'><span>1</span></div></div>"
        "<label>Key <input autocomplete='new-password' value='s3cret-value'></label>"
        "<label>Card <input autocomplete='cc-number' value='4111111111111111'></label><button>OK</button>"
    )
    text = (await session.executor.observe()).text
    assert 'table "Grid" rows=2 headers="A"' in text
    assert "s3cret-value" not in text and "4111" not in text
    assert 'button "OK"' in text


async def test_select_option_refuses_risky_option(session: Session) -> None:
    await session.runtime.page.set_content(
        "<label>Bulk action <select><option>Choose</option><option>Export</option>"
        "<option>Delete selected</option></select></label>"
    )
    await session.executor.observe()
    combo = session.element_id("combobox", "Bulk action")
    assert (await session.executor.execute("select_option", {"element_id": combo, "value": "Export"})).ok
    res = await session.executor.execute("select_option", {"element_id": combo, "value": "Delete selected"})
    assert res.error_code is ErrorCode.FORBIDDEN


async def test_scroll_with_null_args_uses_defaults(session: Session) -> None:
    res = await session.executor.execute("scroll", {"direction": None, "amount_px": None})
    assert res.ok, res.message
