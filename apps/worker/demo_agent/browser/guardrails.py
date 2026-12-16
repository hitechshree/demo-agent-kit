"""Guardrails (docs/build/04-worker.md section 6). Pure logic: every action is checked here before it runs.

The model cannot override a decision. Order: channel, rate, URL, element rules, never-press heuristic,
password / credit-card fields, file inputs. The first deny wins.
"""

from __future__ import annotations

import posixpath
import re
import time
import unicodedata
from collections import deque
from collections.abc import Callable
from dataclasses import dataclass
from functools import lru_cache
from urllib.parse import unquote, urljoin, urlsplit

from demo_agent.browser.safe_regex import rule_regex_search
from demo_agent.contracts import ErrorCode
from demo_agent.knowledge.map_client import ElementRule, ForbiddenRules

MEETING_ONLY_TOOLS = frozenset(
    {"send_meeting_chat", "set_presence", "switch_output", "present_slides", "leave_meeting"}
)
ELEMENT_TOOLS = frozenset({"click", "type_text", "select_option", "hover"})
RATE_LIMIT_ACTIONS = 10
RATE_LIMIT_WINDOW_S = 5.0
_BLOCKED_SCHEMES = ("javascript:", "data:", "vbscript:", "file:", "blob:", "about:")
_DEFAULT_PORTS = {"http": 80, "https": 443}

# 04-worker section 6 list, widened after review (ADR 0009). Names are normalized first (see normalize_name).
NEVER_PRESS = re.compile(
    r"\b(delete|remove|destroy|deactivate|erase|wipe|terminate|revoke|unsubscribe|purchase|transfer|"
    r"cancel (my |the |your )?(subscription|plan|account|membership)|close (my |the |your )?account|"
    r"pay|pay now|buy now|place order|checkout|"
    r"send invite|send invitation|invit\w*|reset (your |my |the )?password|change password|"
    r"log ?out|log ?off|sign ?out|sign ?off|clear all( data)?)\b",
    re.IGNORECASE,
)
# Default deny for compound words such as "Undelete" or "Removeall" (ADR 0009).
NEVER_PRESS_STEMS = re.compile(r"(delete|remove|destroy|deactivate)", re.IGNORECASE)
_INVISIBLE = dict.fromkeys(map(ord, "\u00ad\u200b\u200c\u200d\u2060\ufeff"))
_CONTROL = re.compile(r"[\x00-\x1f\x7f]")


@dataclass(frozen=True)
class ActionTarget:
    """What an element action touches, as captured in the latest observation."""

    role: str
    name: str
    testid: str | None = None
    href: str | None = None
    input_type: str | None = None
    autocomplete: str | None = None
    form_submit_name: str | None = None
    form_submit_testid: str | None = None
    download: bool = False
    alt_names: tuple[str, ...] = ()  # visible text, title, value: checked like the accessible name

    def names(self) -> tuple[str, ...]:
        return (self.name, *self.alt_names)


@dataclass(frozen=True)
class Action:
    tool: str
    target: ActionTarget | None = None
    url: str | None = None
    submit: bool = False
    option_label: str | None = None  # select_option: the option that will be chosen


@dataclass(frozen=True)
class Decision:
    allowed: bool
    rule_id: str | None = None
    kind: str | None = None
    error_code: ErrorCode | None = None
    reason: str = ""

    @staticmethod
    def allow() -> Decision:
        return Decision(allowed=True)


def _deny(rule_id: str, kind: str, code: ErrorCode, reason: str) -> Decision:
    return Decision(allowed=False, rule_id=rule_id, kind=kind, error_code=code, reason=reason)


@lru_cache(maxsize=512)
def glob_to_regex(glob: str, ignore_case: bool = False) -> re.Pattern[str]:
    """`**` matches anything, `*` anything except `/`, `?` one non-`/` character."""
    out: list[str] = []
    i = 0
    while i < len(glob):
        if glob.startswith("**", i):
            out.append(".*")
            i += 2
        elif glob[i] == "*":
            out.append("[^/]*")
            i += 1
        elif glob[i] == "?":
            out.append("[^/]")
            i += 1
        else:
            out.append(re.escape(glob[i]))
            i += 1
    flags = re.DOTALL | (re.IGNORECASE if ignore_case else 0)
    return re.compile("".join(out), flags)  # always used with fullmatch


def _decode_fully(text: str) -> str:
    for _ in range(3):  # handles double-encoded %252e
        decoded = unquote(text)
        if decoded == text:
            break
        text = decoded
    return text


def normalize_url(raw: str, base: str) -> str | None:
    """Absolute, decoded, dot-segment-resolved URL, or None if unsafe.

    Shape: `scheme://host[:port]/path[?query]`; fragments are dropped.
    """
    candidate = raw.strip()
    if candidate.lower().startswith(_BLOCKED_SCHEMES):
        return None
    try:
        parts = urlsplit(urljoin(base, candidate))
        port = parts.port
    except ValueError:
        return None
    if parts.scheme not in _DEFAULT_PORTS or not parts.hostname:
        return None
    try:
        host = parts.hostname.encode("idna").decode("ascii").lower()
    except UnicodeError:
        return None
    path = _decode_fully(parts.path) or "/"
    if _CONTROL.search(path) or _CONTROL.search(_decode_fully(parts.query)):
        return None
    resolved = posixpath.normpath(path) if path != "/" else "/"
    if path.endswith("/") and resolved != "/":
        resolved += "/"
    netloc = host if port in (None, _DEFAULT_PORTS[parts.scheme]) else f"{host}:{port}"
    query = f"?{_decode_fully(parts.query)}" if parts.query else ""
    return f"{parts.scheme}://{netloc}{resolved}{query}"


def _strip_query(url: str) -> str:
    return url.split("?", 1)[0]


def url_allowed(url: str, allowlist: tuple[str, ...]) -> bool:
    """`url` must already be normalized. Query strings are ignored for the allowlist."""
    bare = _strip_query(url)
    return any(
        glob_to_regex(g).fullmatch(bare) or glob_to_regex(g).fullmatch(bare.rstrip("/")) for g in allowlist
    )


def _url_variants(url: str) -> tuple[str, ...]:
    """With and without query and trailing slash, so `/admin/**` also covers `/admin`."""
    bare = _strip_query(url).rstrip("/")
    return (url, bare, bare + "/")


def forbidden_glob_matches(glob: str, url: str) -> bool:
    """Forbidden rules match case-insensitively: many servers treat paths that way (deny by default)."""
    pattern = glob_to_regex(glob, ignore_case=True)
    return any(pattern.fullmatch(v) for v in _url_variants(url))


def normalize_name(name: str) -> str:
    """NFKC, invisible chars removed, `-`/`_` as spaces; whitespace collapsed ("Log-out" -> "Log out")."""
    text = unicodedata.normalize("NFKC", name).translate(_INVISIBLE)
    return " ".join(re.sub(r"[-_]", " ", text).split())


def _clean_name(name: str) -> str:
    return " ".join(name.split())


def element_rule_matches(rule: ElementRule, target: ActionTarget) -> bool:
    if rule.role and rule.role.lower() != target.role.lower():
        return False
    # Time-limited and fail closed: an invalid or too slow pattern counts as a match (ADR 0040).
    if rule.name_regex and not any(
        rule_regex_search(rule.name_regex, _clean_name(n), rule.id)
        or rule_regex_search(rule.name_regex, normalize_name(n), rule.id)
        for n in target.names()
    ):
        return False
    if rule.testid and rule.testid != target.testid:
        return False
    return bool(rule.role or rule.name_regex or rule.testid)


def never_press_matches(name: str, exceptions: tuple[str, ...] = ()) -> bool:
    clean = normalize_name(name)
    if clean.lower() in {normalize_name(e).lower() for e in exceptions}:
        return False
    return bool(NEVER_PRESS.search(clean) or NEVER_PRESS_STEMS.search(clean))


class Guardrails:
    """Stateful only for the rate limiter; one instance per session."""

    def __init__(
        self,
        rules: ForbiddenRules,
        url_allowlist: tuple[str, ...],
        base_url: str,
        channel: str,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._rules = rules
        self._allowlist = url_allowlist
        self._base = base_url
        self._channel = channel
        self._clock = clock
        self._recent: deque[float] = deque()

    def check(self, action: Action) -> Decision:
        for step in (self._check_channel, self._check_rate, self._check_url, self._check_element):
            decision = step(action)
            if not decision.allowed:
                return decision
        return Decision.allow()

    def check_live(self, action: Action) -> Decision:
        """Re-check just before acting, with the element as it is now (no rate-limit charge)."""
        for step in (self._check_url, self._check_element):
            decision = step(action)
            if not decision.allowed:
                return decision
        return Decision.allow()

    def is_blocked(self, target: ActionTarget) -> bool:
        """Observation marking: forbidden element rule, never-press heuristic, or forbidden link target."""
        if any(element_rule_matches(r, target) for r in self._rules.elements):
            return True
        if target.role in ("button", "link", "menuitem") and any(
            never_press_matches(n, self._rules.never_press_exceptions) for n in target.names()
        ):
            return True
        if target.download:
            return True
        return bool(target.href) and not self.check_url(target.href or "").allowed

    def check_url(self, raw_url: str) -> Decision:
        url = normalize_url(raw_url, self._base)
        if url is None:
            return _deny("url.unsafe", "url", ErrorCode.NAVIGATION_BLOCKED, "unsafe or unparsable URL")
        for rule in self._rules.urls:
            if forbidden_glob_matches(rule.glob, url):
                return _deny(rule.id, "url", ErrorCode.FORBIDDEN, "forbidden page")
        if not url_allowed(url, self._allowlist):
            return _deny("url.allowlist", "url", ErrorCode.NAVIGATION_BLOCKED, "outside the app allowlist")
        return Decision.allow()

    def check_request(self, method: str, raw_url: str) -> Decision:
        url = normalize_url(raw_url, self._base) or raw_url
        for rule in self._rules.requests:
            if rule.method.upper() == method.upper() and forbidden_glob_matches(rule.url_glob, url):
                return _deny(rule.id, "request", ErrorCode.FORBIDDEN, f"{method.upper()} request blocked")
        return Decision.allow()

    def _check_channel(self, action: Action) -> Decision:
        if action.tool in MEETING_ONLY_TOOLS and self._channel != "meeting":
            return _deny("channel", "channel", ErrorCode.NOT_AVAILABLE_IN_CHANNEL, "meeting-only tool")
        return Decision.allow()

    def _check_rate(self, action: Action) -> Decision:
        now = self._clock()
        while self._recent and now - self._recent[0] > RATE_LIMIT_WINDOW_S:
            self._recent.popleft()
        if len(self._recent) >= RATE_LIMIT_ACTIONS:
            return _deny("rate", "rate", ErrorCode.RATE_LIMITED, "more than 10 actions in 5 s")
        self._recent.append(now)
        return Decision.allow()

    def _check_url(self, action: Action) -> Decision:
        if action.tool == "navigate" and action.url is not None:
            return self.check_url(action.url)
        if action.tool == "click" and action.target and action.target.href:
            return self.check_url(action.target.href)
        return Decision.allow()

    def _check_element(self, action: Action) -> Decision:
        target = action.target
        if target is None or action.tool not in ELEMENT_TOOLS:
            return Decision.allow()
        for rule in self._rules.elements:
            if element_rule_matches(rule, target):
                return _deny(
                    rule.id, "element", ErrorCode.FORBIDDEN, f'"{_clean_name(target.name)}" is forbidden'
                )
            if action.tool == "type_text" and action.submit and target.form_submit_name is not None:
                submit = ActionTarget(
                    role="button", name=target.form_submit_name, testid=target.form_submit_testid
                )
                if element_rule_matches(rule, submit):
                    return _deny(rule.id, "element", ErrorCode.FORBIDDEN, "form submit is forbidden")
        names = list(target.names())
        if action.tool == "type_text" and action.submit and target.form_submit_name:
            names.append(target.form_submit_name)
        if action.tool == "select_option" and action.option_label is not None:
            names.append(action.option_label)
        if action.tool in ("click", "type_text", "select_option") and any(
            never_press_matches(n, self._rules.never_press_exceptions) for n in names
        ):
            return _deny("never_press", "element", ErrorCode.FORBIDDEN, "matches the never-press list")
        return self._check_field(action, target)

    @staticmethod
    def _check_field(action: Action, target: ActionTarget) -> Decision:
        input_type = (target.input_type or "").lower()
        autocomplete = (target.autocomplete or "").lower()
        if action.tool == "type_text" and (input_type == "password" or autocomplete.endswith("password")):
            return _deny("password_field", "element", ErrorCode.PASSWORD_FIELD, "password field")
        if action.tool == "type_text" and autocomplete.startswith("cc-"):
            return _deny("credit_card_field", "element", ErrorCode.FORBIDDEN, "credit card field")
        if action.tool == "click" and target.download:
            return _deny("download", "download", ErrorCode.FORBIDDEN, "downloads are disabled in demos")
        if input_type == "file":
            return _deny("file_input", "element", ErrorCode.FORBIDDEN, "file inputs need upload_sample_file")
        return Decision.allow()
