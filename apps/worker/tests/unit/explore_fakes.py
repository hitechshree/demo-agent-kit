"""A fake target app for the explorer tests: pages of raw elements, observed with the real observation builder
and guarded by the real guardrails (a blocked action emits `guardrail.blocked` like the executor does)."""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any
from urllib.parse import urljoin, urlsplit

from demo_agent import contracts as c
from demo_agent.browser import observation as obs_mod
from demo_agent.browser.guardrails import Action, Guardrails
from demo_agent.browser.observation import BuiltObservation, RawElement, RawSnapshot
from demo_agent.knowledge.map_client import ElementRule, ForbiddenRules, ProductMap, UrlRule

BASE = "http://app.test"


def el(role: str, name: str, href: str | None = None, **extra: Any) -> dict[str, Any]:
    return {"role": role, "name": name, "href": (BASE + href) if href else None, **extra}


NAV = [
    el("link", "Dashboard", "/"),
    el("link", "Customers", "/customers"),
    el("link", "Reports", "/reports"),
    el("link", "Settings", "/settings"),
]
SITE: dict[str, list[dict[str, Any]]] = {
    "/": [
        *NAV,
        el("heading", "Dashboard"),
        el("link", "Partner site", None, href_raw="https://external.example"),
    ],
    "/customers": [
        *NAV,
        el("heading", "Customers"),
        el("searchbox", "Search customers"),
        el("link", "Acme", "/customers/1"),
        el("link", "Globex", "/customers/2"),
        el("link", "Initech", "/customers/3"),
        el("button", "Delete selected"),
        el("link", "New customer", "/customers/new"),
    ],
    "/customers/new": [*NAV, el("heading", "New customer"), el("textbox", "Name"), el("button", "Save")],
    "/reports": [
        *NAV,
        el("heading", "Reports"),
        el("tab", "By region", states=("selected",)),
        el("tab", "By rep"),
        el("tab", "Export all"),
        el("link", "Export", "/reports/export", download=True),
        el("menuitem", "Sales", None),
    ],
    "/reports/sales": [*NAV, el("heading", "Sales report")],
    "/settings": [
        *NAV,
        el("heading", "Settings"),
        el("link", "Profile", "/settings/profile"),
        el("link", "Billing", "/settings/billing"),
        el("link", "Log out", "/logout"),
        el("button", "Delete account"),
    ],
    "/settings/profile": [*NAV, el("heading", "Profile")],
    "/settings/billing": [*NAV, el("heading", "Billing")],
    "/logout": [el("heading", "Bye")],
}
for i, name in ((1, "Acme"), (2, "Globex"), (3, "Initech")):
    SITE[f"/customers/{i}"] = [
        *NAV,
        el("heading", name),
        el("tab", "Overview", states=("selected",)),
        el("tab", "Invoices"),
        el("link", "Back to customers", "/customers"),
    ]

RULES = ForbiddenRules(
    elements=(ElementRule(id="fr-element-0", role="button", name_regex="(?i)delete account"),),
    urls=(UrlRule(id="fr-url-1", glob="**/settings/billing**"),),
)
PRODUCT_MAP = ProductMap(app_name="Fake", base_url=BASE, url_allowlist=(f"{BASE}/**", BASE), forbidden=RULES)


class FakeTime:
    """Monotonic clock whose sleep advances time at once (shared by guardrails and explorer pacing)."""

    def __init__(self) -> None:
        self.now = 0.0
        self.slept = 0.0

    def __call__(self) -> float:
        return self.now

    async def sleep(self, seconds: float) -> None:
        self.now += max(0.0, seconds)
        self.slept += max(0.0, seconds)


def guardrails(clock: FakeTime | None = None) -> Guardrails:
    return Guardrails(RULES, PRODUCT_MAP.url_allowlist, BASE, "widget", clock=clock or FakeTime())


def raw_elements(path: str) -> list[RawElement]:
    out = []
    for i, item in enumerate(SITE.get(path, [el("heading", "Not found")])):
        href = item.get("href") or item.get("href_raw")
        out.append(
            RawElement(
                idx=i,
                doc_index=i,
                role=item["role"],
                name=item["name"],
                states=tuple(item.get("states", ())),
                bbox=(0.0, float(i * 20), 100.0, 18.0),
                in_viewport=True,
                href=href,
                download=bool(item.get("download", False)),
            )
        )
    return out


@dataclass
class FakeSiteBrowser:
    time: FakeTime = field(default_factory=FakeTime)
    guard: Guardrails = field(init=False)
    path: str = "/"
    clicks_to: dict[tuple[str, str], str] = field(
        default_factory=lambda: {("/reports", "Sales"): "/reports/sales"}
    )
    events: list[tuple[str, dict[str, Any]]] = field(default_factory=list)
    actions: list[tuple[str, dict[str, Any]]] = field(default_factory=list)
    fail_paths: set[str] = field(default_factory=set)
    shots: list[str] = field(default_factory=list)
    generation: int = 0
    latest: BuiltObservation | None = None
    redirect: Callable[[str], str] = lambda p: p

    def __post_init__(self) -> None:
        self.guard = guardrails(self.time)

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation:
        self.generation += 1
        snap = RawSnapshot(
            url=BASE + self.path,
            title=self.path,
            scroll_y=0,
            scroll_max_y=0,
            items=tuple(raw_elements(self.path)),
        )
        self.latest = obs_mod.build(snap, PRODUCT_MAP, self.guard.is_blocked, self.generation)
        return self.latest

    def _blocked(self, decision: Any, started: str) -> c.ToolResult:
        self.events.append(("guardrail.blocked", {"rule_id": decision.rule_id, "kind": decision.kind}))
        code = decision.error_code or c.ErrorCode.FORBIDDEN
        return c.ToolResult(ok=False, message="Blocked.", page_changed=False, error_code=code, duration_ms=1)

    async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        self.actions.append((tool, raw_args))
        if tool == "navigate":
            url = urljoin(BASE + "/", str(raw_args["url"]))
            decision = self.guard.check(Action(tool="navigate", url=url))
            if not decision.allowed:
                return self._blocked(decision, url)
            path = urlsplit(url).path or "/"
            if path in self.fail_paths:
                return c.ToolResult(
                    ok=False,
                    message="Timeout.",
                    page_changed=False,
                    error_code=c.ErrorCode.TIMEOUT,
                    duration_ms=1,
                )
            self.path = self.redirect(path)
        elif tool == "click":
            assert self.latest is not None
            ref = self.latest.refs[int(raw_args["element_id"])]
            decision = self.guard.check(Action(tool="click", target=ref.target()))
            if not decision.allowed:
                return self._blocked(decision, ref.raw.name)
            self.path = self.clicks_to.get((self.path, ref.raw.name), self.path)
        await self.observe()
        return c.ToolResult(ok=True, message="ok", page_changed=True, duration_ms=1)

    async def screenshot(self, pattern: str) -> str | None:
        self.shots.append(pattern)
        return f"screens/{len(self.shots)}.jpg"
