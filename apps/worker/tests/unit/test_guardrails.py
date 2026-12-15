from __future__ import annotations

from typing import Any

import pytest

from demo_agent.browser.guardrails import (
    Action,
    ActionTarget,
    Guardrails,
    element_rule_matches,
    glob_to_regex,
    never_press_matches,
    normalize_url,
)
from demo_agent.contracts import ErrorCode
from demo_agent.knowledge.map_client import ElementRule, ForbiddenRules, RequestRule, UrlRule

BASE = "https://app.acme.com"
RULES = ForbiddenRules(
    elements=(
        ElementRule(id="fr-delete", role="button", name_regex="(?i)delete account"),
        ElementRule(id="fr-testid", testid="danger-zone"),
    ),
    urls=(UrlRule(id="fr-billing", glob="**/settings/billing**"),),
    requests=(RequestRule(id="fr-del", method="DELETE", url_glob="**"),),
    never_press_exceptions=("Remove filter",),
)


class Clock:
    def __init__(self) -> None:
        self.now = 0.0

    def __call__(self) -> float:
        return self.now


def make(channel: str = "widget", clock: Clock | None = None) -> Guardrails:
    return Guardrails(RULES, (f"{BASE}/**",), BASE, channel, clock or Clock())


def nav(url: str, g: Guardrails | None = None) -> tuple[bool, ErrorCode | None]:
    d = (g or make()).check(Action(tool="navigate", url=url))
    return d.allowed, d.error_code


def btn(name: str, **kw: Any) -> ActionTarget:
    return ActionTarget(role="button", name=name, **kw)


# --- URL allowlist ---------------------------------------------------------------------------------------


@pytest.mark.parametrize(
    "url",
    [
        f"{BASE}/reports",
        f"{BASE}/",
        BASE,
        "/customers?q=acme#top",
        f"{BASE}/a/b/../c",
        "https://APP.acme.com:443/x",
    ],
)
def test_allowed_urls(url: str) -> None:
    assert nav(url) == (True, None)


@pytest.mark.parametrize(
    "url",
    [
        "https://evil.example/",
        "https://sub.app.acme.com/",  # subdomain not allowed unless the glob says *.
        "http://app.acme.com/reports",  # scheme mismatch
        "https://app.acme.com.evil.example/",
        "https://app.acme.com:8443/",
        "javascript:alert(1)",
        "JavaScript:alert(1)",
        "data:text/html,<script>1</script>",
        "https://\u0430pp.acme.com/",  # IDN homograph (Cyrillic a)
        "//evil.example/x",
    ],
)
def test_blocked_urls(url: str) -> None:
    allowed, code = nav(url)
    assert not allowed
    assert code is ErrorCode.NAVIGATION_BLOCKED


@pytest.mark.parametrize(
    "url",
    [
        f"{BASE}/settings/billing",
        f"{BASE}/settings/billing?tab=cards",
        f"{BASE}/reports/../settings/billing",
        f"{BASE}/reports/%2e%2e/settings/billing",
        f"{BASE}/reports/%252e%252e/settings/billing",
        f"{BASE}/settings/billing#plans",
    ],
)
def test_forbidden_url_rules_beat_allowlist(url: str) -> None:
    assert nav(url) == (False, ErrorCode.FORBIDDEN)


def test_subdomain_glob_allows_subdomains() -> None:
    g = Guardrails(RULES, ("https://*.acme.com/**",), BASE, "widget", Clock())
    assert nav("https://eu.acme.com/x", g) == (True, None)
    assert nav("https://acme.com.evil.example/x", g)[0] is False


def test_normalize_url_shapes() -> None:
    assert normalize_url("/a/./b/../c?x=%20y", BASE) == "https://app.acme.com/a/c?x= y"
    assert normalize_url("https://Bücher.example/", BASE) == "https://xn--bcher-kva.example/"
    assert normalize_url("ftp://x/", BASE) is None
    assert normalize_url("http://[bad", BASE) is None


def test_glob_semantics() -> None:
    assert glob_to_regex("/a/*/c").match("/a/b/c")
    assert not glob_to_regex("/a/*/c").match("/a/b/x/c")
    assert glob_to_regex("/a/**").match("/a/b/x/c")
    assert glob_to_regex("/a?c").match("/abc")


def test_click_on_link_checks_its_href() -> None:
    link = ActionTarget(role="link", name="Billing", href=f"{BASE}/settings/billing")
    d = make().check(Action(tool="click", target=link))
    assert (d.allowed, d.error_code, d.rule_id) == (False, ErrorCode.FORBIDDEN, "fr-billing")
    ext = ActionTarget(role="link", name="Partner", href="https://external.example")
    assert make().check(Action(tool="click", target=ext)).error_code is ErrorCode.NAVIGATION_BLOCKED


# --- element rules ---


def test_element_rule_regex_case_insensitive_and_whitespace() -> None:
    d = make().check(Action(tool="click", target=btn("  DELETE\n   account ")))
    assert (d.allowed, d.rule_id, d.error_code) == (False, "fr-delete", ErrorCode.FORBIDDEN)


def test_element_rule_role_mismatch_does_not_match_rule() -> None:
    rule = RULES.elements[0]
    assert not element_rule_matches(rule, ActionTarget(role="link", name="Delete account"))


def test_element_rule_by_testid() -> None:
    d = make().check(
        Action(tool="hover", target=ActionTarget(role="region", name="Zone", testid="danger-zone"))
    )
    assert d.rule_id == "fr-testid"


def test_empty_rule_never_matches() -> None:
    assert not element_rule_matches(ElementRule(id="x"), btn("anything"))


def test_is_blocked_marks_forbidden_and_heuristic_elements() -> None:
    g = make()
    assert g.is_blocked(btn("Delete account"))
    assert g.is_blocked(btn("Invite user"))
    assert g.is_blocked(ActionTarget(role="link", name="Billing", href="/settings/billing"))
    assert not g.is_blocked(btn("Export"))
    assert not g.is_blocked(ActionTarget(role="textbox", name="Remove notes"))


# --- never-press heuristic ---


@pytest.mark.parametrize(
    "name",
    [
        "Delete", "Remove user", "Destroy", "Deactivate", "Cancel subscription", "Close account", "Pay now",
        "Purchase", "Transfer funds", "Send invite", "Invite user", "Reset password", "Logout", "Log out",
        "Sign out", "Signout", "Undelete",
    ],
)  # fmt: skip
def test_never_press_keywords(name: str) -> None:
    assert never_press_matches(name)
    assert make().check(Action(tool="click", target=btn(name))).error_code is ErrorCode.FORBIDDEN


@pytest.mark.parametrize("name", ["Export", "Save invoice", "Invoices", "Signature", "Transferable"])
def test_never_press_allows_safe_names(name: str) -> None:
    assert not never_press_matches(name)


def test_tenant_exception_allows_heuristic_match() -> None:
    assert make().check(Action(tool="click", target=btn("Remove  filter"))).allowed


def test_type_text_with_submit_checks_the_forms_submit_button() -> None:
    field = ActionTarget(role="textbox", name="Email", form_submit_name="Send invite")
    assert make().check(Action(tool="type_text", target=field, submit=True)).error_code is ErrorCode.FORBIDDEN
    assert make().check(Action(tool="type_text", target=field, submit=False)).allowed


def test_type_text_submit_checks_element_rule_on_submit_button() -> None:
    field = ActionTarget(role="textbox", name="Confirm", form_submit_name="Delete account")
    assert make().check(Action(tool="type_text", target=field, submit=True)).rule_id == "fr-delete"


# --- fields ---


def test_password_field_denied() -> None:
    field = ActionTarget(role="textbox", name="Password", input_type="password")
    assert make().check(Action(tool="type_text", target=field)).error_code is ErrorCode.PASSWORD_FIELD


def test_credit_card_field_denied() -> None:
    field = ActionTarget(role="textbox", name="Card", autocomplete="cc-number")
    assert make().check(Action(tool="type_text", target=field)).rule_id == "credit_card_field"


def test_download_link_denied_and_marked() -> None:
    link = ActionTarget(role="button", name="Export", href=f"{BASE}/reports/export", download=True)
    d = make().check(Action(tool="click", target=link))
    assert (d.rule_id, d.kind, d.error_code) == ("download", "download", ErrorCode.FORBIDDEN)
    assert make().is_blocked(link)
    assert make().check(Action(tool="hover", target=link)).allowed


def test_file_input_denied() -> None:
    field = ActionTarget(role="button", name="Choose file", input_type="file")
    assert make().check(Action(tool="click", target=field)).rule_id == "file_input"


# --- requests, channel, rate ---


def test_request_rules() -> None:
    g = make()
    assert g.check_request("GET", f"{BASE}/api/x").allowed
    assert g.check_request("delete", f"{BASE}/api/x").rule_id == "fr-del"


def test_meeting_tools_only_in_meetings() -> None:
    blocked = make("widget").check(Action(tool="send_meeting_chat"))
    assert blocked.error_code is ErrorCode.NOT_AVAILABLE_IN_CHANNEL
    assert make("meeting").check(Action(tool="send_meeting_chat")).allowed


def test_rate_limit_11th_action_in_5_seconds_denied_then_recovers() -> None:
    clock = Clock()
    g = make(clock=clock)
    for i in range(10):
        clock.now = i * 0.4
        assert g.check(Action(tool="observe")).allowed
    clock.now = 4.0
    assert g.check(Action(tool="observe")).error_code is ErrorCode.RATE_LIMITED
    clock.now = 10.0
    assert g.check(Action(tool="observe")).allowed


# --- review hardening (ADR 0009) ---


@pytest.mark.parametrize(
    "name",
    [
        "Sign-out", "Log-out", "Logoff", "Send invitation", "Invite teammate", "Reset your password",
        "Cancel my subscription", "Cancel plan", "Erase", "Clear all data", "Pay", "Buy now", "Place order",
        "Terminate", "Revoke access", "Unsubscribe", "Del\u200bete", "\uff24\uff25\uff2c\uff25\uff34\uff25",
    ],
)  # fmt: skip
def test_widened_never_press(name: str) -> None:
    assert never_press_matches(name)


@pytest.mark.parametrize(
    "name", ["Payments", "Invoices", "Cancel", "Reports", "Transferable", "Clear filter"]
)
def test_widened_never_press_keeps_safe_names(name: str) -> None:
    assert not never_press_matches(name)


def test_alt_names_are_checked() -> None:
    hidden = ActionTarget(role="button", name="Actions", alt_names=("Delete",))
    assert make().check(Action(tool="click", target=hidden)).error_code is ErrorCode.FORBIDDEN
    assert make().is_blocked(hidden)
    rule_hit = ActionTarget(role="button", name="Go", alt_names=("Delete account",))
    assert make().check(Action(tool="click", target=rule_hit)).rule_id == "fr-delete"


def test_select_option_checks_chosen_option() -> None:
    combo = ActionTarget(role="combobox", name="Bulk action")
    assert make().check(
        Action(tool="select_option", target=combo, option_label="Delete selected")
    ).error_code is (ErrorCode.FORBIDDEN)
    assert make().check(Action(tool="select_option", target=combo, option_label="Export")).allowed


def test_submit_button_testid_rule() -> None:
    field = ActionTarget(role="textbox", name="Name", form_submit_name="Go", form_submit_testid="danger-zone")
    assert make().check(Action(tool="type_text", target=field, submit=True)).rule_id == "fr-testid"


def test_autocomplete_password_field() -> None:
    field = ActionTarget(role="textbox", name="Secret", input_type="text", autocomplete="new-password")
    assert make().check(Action(tool="type_text", target=field)).error_code is ErrorCode.PASSWORD_FIELD


@pytest.mark.parametrize(
    "url", [f"{BASE}/settings/Billing", f"{BASE}/SETTINGS/billing/", f"{BASE}/x/../settings/billing"]
)
def test_forbidden_urls_case_insensitive(url: str) -> None:
    assert nav(url) == (False, ErrorCode.FORBIDDEN)


def test_forbidden_dir_glob_covers_bare_path() -> None:
    rules = ForbiddenRules(urls=(UrlRule(id="adm", glob="**/admin/**"),))
    g = Guardrails(rules, (f"{BASE}/**",), BASE, "widget", Clock())
    for url in (f"{BASE}/admin", f"{BASE}/Admin/x", f"{BASE}/x/../admin"):
        assert g.check(Action(tool="navigate", url=url)).error_code is ErrorCode.FORBIDDEN


def test_control_characters_rejected_and_request_rules_dotall() -> None:
    assert nav(f"{BASE}/export?a=%0A&b=1") == (False, ErrorCode.NAVIGATION_BLOCKED)
    rules = ForbiddenRules(requests=(RequestRule(id="exp", method="GET", url_glob="**/export**"),))
    g = Guardrails(rules, (f"{BASE}/**",), BASE, "widget", Clock())
    assert g.check_request("GET", f"{BASE}/export?a=%0A&b=1").rule_id == "exp"
    assert g.check_request("GET", f"{BASE}/Export").rule_id == "exp"


def test_check_live_does_not_charge_rate_limit() -> None:
    clock = Clock()
    g = make(clock=clock)
    for _ in range(20):
        assert g.check_live(Action(tool="click", target=btn("Export"))).allowed
    assert g.check(Action(tool="observe")).allowed
    assert g.check_live(Action(tool="click", target=btn("Delete"))).error_code is ErrorCode.FORBIDDEN
