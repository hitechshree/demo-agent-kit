"""Playbook matching and execution (04-worker.md section 9.1).

A playbook is a recorded, deterministic demo path. Matching: the buyer utterance is embedded with the same
model as
the playbook intents and compared by cosine similarity; a trigger phrase found in the utterance adds 0.05.
At or above
the threshold (default 0.82) the playbook runs instead of free-form tool use.

Execution: each step names a tool and its arguments. Elements are addressed by role and accessible name
(never by
selector or coordinates); the runner resolves them to the ids of the latest observation and runs the step
through the
action executor, so every guardrail applies (hard rules 1-3). After each step its `expect` is checked (URL
glob or
element present). On failure the fast model may propose ONE recovery tool call (prompt `recovery_step`), at
most twice
per step; then the playbook aborts with PLAYBOOK_FAILED.
"""

from __future__ import annotations

import fnmatch
import json
import re
from collections.abc import Awaitable, Callable, Mapping, Sequence
from dataclasses import dataclass, field
from typing import Any, Protocol
from urllib.parse import urlsplit

import jsonschema
import structlog
from pydantic import BaseModel, ConfigDict, Field

from demo_agent.agent import prompts
from demo_agent.browser.observation import BuiltObservation
from demo_agent.contracts import models as c
from demo_agent.providers.embeddings import EmbeddingProvider, cosine
from demo_agent.providers.llm import ChatMessage, LlmProvider, ToolSpec
from demo_agent.tools.registry import BROWSER_TOOLS

log = structlog.get_logger(__name__)

MATCH_THRESHOLD = 0.82
TRIGGER_BOOST = 0.05
MAX_RECOVERY_ATTEMPTS = 2
_PARAM = "{{%s}}"


class _Model(BaseModel):
    model_config = ConfigDict(frozen=True, extra="ignore")


class ElementExpect(_Model):
    role: str
    name: str
    state: str | None = None


class Expect(_Model):
    url_glob: str | None = None
    element: ElementExpect | None = None


class PlaybookStep(_Model):
    tool: str
    args: dict[str, Any] = Field(default_factory=dict)
    narration: str = ""
    expect: Expect | None = None


class Playbook(_Model):
    id: str
    intent: str
    trigger_phrases: tuple[str, ...] = ()
    steps: tuple[PlaybookStep, ...] = ()
    success_check: Expect | None = None
    params_schema: dict[str, Any] | None = None
    version: int = 1


@dataclass(frozen=True)
class PlaybookMatch:
    playbook: Playbook
    score: float


@dataclass(frozen=True)
class PlaybookResult:
    ok: bool
    playbook_id: str
    steps_done: int
    failed_step: int | None = None
    reason: str = ""
    summary: str = ""


class BrowserActions(Protocol):
    """The action executor (browser/executor.py) as the playbook runner sees it."""

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation: ...

    async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult: ...


EventSink = Callable[[str, dict[str, Any]], None]
Narrate = Callable[[str], Awaitable[None]]


class PlaybookMatcher:
    """Embeds published playbook intents once per session; `match` scores one utterance."""

    def __init__(
        self, playbooks: Sequence[Playbook], embedder: EmbeddingProvider, threshold: float = MATCH_THRESHOLD
    ) -> None:
        self._playbooks = tuple(playbooks)
        self._embedder = embedder
        self.threshold = threshold
        self._vectors: list[list[float]] | None = None

    @property
    def playbooks(self) -> tuple[Playbook, ...]:
        return self._playbooks

    def by_id(self, playbook_id: str) -> Playbook | None:
        return next((p for p in self._playbooks if p.id == playbook_id), None)

    async def prepare(self) -> None:
        if self._vectors is None and self._playbooks:
            self._vectors = await self._embedder.embed([p.intent for p in self._playbooks])

    async def match(self, utterance: str) -> PlaybookMatch | None:
        """Best playbook at or above the threshold, else None. Embedding failure = no match (free-form)."""
        if not self._playbooks or not utterance.strip():
            return None
        try:
            await self.prepare()
            (query,) = await self._embedder.embed([utterance])
        except Exception as exc:
            log.warning("playbook.match_failed", reason=type(exc).__name__)
            return None
        assert self._vectors is not None
        lowered = utterance.lower()
        best: PlaybookMatch | None = None
        for playbook, vector in zip(self._playbooks, self._vectors, strict=True):
            score = cosine(query, vector)
            if any(t.lower() in lowered for t in playbook.trigger_phrases if t.strip()):
                score += TRIGGER_BOOST
            if best is None or score > best.score:
                best = PlaybookMatch(playbook, score)
        return best if best is not None and best.score >= self.threshold else None


def fill_params(value: Any, params: Mapping[str, str]) -> Any:
    """Replace `{{name}}` placeholders in string arguments with the playbook parameters."""
    if isinstance(value, str):
        for key, replacement in params.items():
            value = value.replace(_PARAM % key, replacement)
        return value
    if isinstance(value, dict):
        return {k: fill_params(v, params) for k, v in value.items()}
    if isinstance(value, list):
        return [fill_params(v, params) for v in value]
    return value


def find_element(built: BuiltObservation, role: str, name: str, state: str | None = None) -> int | None:
    """Id of the first observed element with this role and accessible name (case-insensitive, exact first)."""
    wanted = name.strip().lower()
    candidates = [e for e in built.observation.elements if e.role == role]
    for exact in (True, False):
        for element in candidates:
            label = element.name.strip().lower()
            matched = (label == wanted) if exact else (wanted in label)
            if matched and (state is None or state in {s.value for s in element.states}):
                return element.id
    return None


def expectation_met(built: BuiltObservation, expect: Expect | None) -> bool:
    if expect is None:
        return True
    if expect.url_glob is not None:
        path = urlsplit(built.observation.url).path or "/"
        if not fnmatch.fnmatchcase(path, expect.url_glob):
            return False
    if expect.element is not None:
        e = expect.element
        return find_element(built, e.role, e.name, e.state) is not None
    return True


_PLACEHOLDER = re.compile(r"\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")
MAX_PARAM_CHARS = 200
_SECRET_ARGS = frozenset({"text", "value"})


def placeholders(playbook: Playbook) -> frozenset[str]:
    """Names of the `{{param}}` placeholders the playbook's steps and checks use."""
    blob = json.dumps(
        [s.model_dump() for s in playbook.steps]
        + [playbook.success_check.model_dump() if playbook.success_check else None],
        ensure_ascii=False,
    )
    return frozenset(_PLACEHOLDER.findall(blob))


def check_params(playbook: Playbook, params: Mapping[str, str]) -> str:
    """Empty when `params` fill exactly the playbook's placeholders with short values; else the reason."""
    needed = placeholders(playbook)
    missing = sorted(needed - params.keys())
    if missing:
        return f"missing parameters: {', '.join(missing)}"
    unknown = sorted(params.keys() - needed)
    if unknown:
        return f"unknown parameters: {', '.join(unknown)}"
    if any(len(v) > MAX_PARAM_CHARS or "{{" in v for v in params.values()):
        return "parameter value too long or invalid"
    if playbook.params_schema:
        try:
            jsonschema.validate(dict(params), playbook.params_schema)
        except jsonschema.ValidationError as exc:
            return f"parameters invalid: {exc.message[:120]}"
        except jsonschema.SchemaError:
            return "playbook parameter schema is invalid"
    return ""


def _redacted_args(args: Mapping[str, Any]) -> dict[str, Any]:
    """Step args for a prompt: typed text and values are never shown (hard rules 4 and 12)."""
    return {k: (f"<{len(str(v))} chars>" if k in _SECRET_ARGS else v) for k, v in args.items()}


@dataclass
class PlaybookRunner:
    """Runs one playbook through the action executor.

    `recovery_tools` are the browser tools the recovery model may use; leave `llm` None to disable recovery.
    """

    browser: BrowserActions
    emit: EventSink
    llm: LlmProvider | None = None
    fast_model: str = ""
    recovery_tools: Sequence[ToolSpec] = ()
    narrate: Narrate | None = None
    recoveries: int = field(default=0, init=False)

    def __post_init__(self) -> None:
        # The recovery model may only use browser tools, which all go through the action executor.
        self.recovery_tools = tuple(t for t in self.recovery_tools if t.name in BROWSER_TOOLS)

    async def run(self, playbook: Playbook, params: Mapping[str, str] | None = None) -> PlaybookResult:
        params = dict(params or {})
        problem = check_params(playbook, params)
        self.emit("playbook.started", {"playbook_id": playbook.id, "version": playbook.version})
        if problem:
            return self._finish(playbook, False, 0, 0, problem)
        for index, step in enumerate(playbook.steps):
            if self.narrate is not None and step.narration:
                await self.narrate(fill_params(step.narration, params))
            ok, reason = await self._run_step(index, step, params)
            self.emit("playbook.step", {"playbook_id": playbook.id, "step_index": index, "ok": ok})
            if not ok:
                return self._finish(playbook, False, index, index, reason)
        built = await self.browser.observe()
        if not expectation_met(built, playbook.success_check):
            return self._finish(
                playbook, False, len(playbook.steps), len(playbook.steps), "success check failed"
            )
        return self._finish(playbook, True, len(playbook.steps), None, "")

    def _finish(
        self, playbook: Playbook, ok: bool, done: int, failed: int | None, reason: str
    ) -> PlaybookResult:
        self.emit("playbook.finished", {"playbook_id": playbook.id, "ok": ok, "step_index": failed})
        summary = (
            f"Playbook '{playbook.intent}' completed: {done} steps."
            if ok
            else f"Playbook '{playbook.intent}' failed at step {failed}: {reason}."
        )
        return PlaybookResult(ok, playbook.id, done, failed, reason, summary)

    async def _run_step(self, index: int, step: PlaybookStep, params: Mapping[str, str]) -> tuple[bool, str]:
        args = fill_params(step.args, params)
        built = await self.browser.observe()
        resolved, error = self._resolve(args, built)
        if resolved is None:
            result: c.ToolResult | None = None
            reason = error
        else:
            result = await self.browser.execute(step.tool, resolved)
            reason = "" if result.ok else (result.error_code.value if result.error_code else "failed")
        if result is not None and result.error_code in (
            c.ErrorCode.FORBIDDEN,
            c.ErrorCode.NAVIGATION_BLOCKED,
        ):
            return False, reason  # a guardrail refusal is final: never "recover" around it
        expect = (
            None
            if step.expect is None
            else Expect.model_validate(fill_params(step.expect.model_dump(), params))
        )
        built = await self.browser.observe()
        if result is not None and result.ok and expectation_met(built, expect):
            return True, ""
        if result is not None and result.ok:
            reason = "expected screen not reached"
        for _ in range(MAX_RECOVERY_ATTEMPTS):
            recovered, refused = await self._recover(step, reason, built)
            if refused:
                return False, refused  # a guardrail refusal during recovery is final too
            if not recovered:
                break
            built = await self.browser.observe()
            if expectation_met(built, expect):
                return True, ""
        return False, reason or "step failed"

    @staticmethod
    def _resolve(args: dict[str, Any], built: BuiltObservation) -> tuple[dict[str, Any] | None, str]:
        """Turn `target: {role, name}` into the `element_id` of the current observation."""
        target = args.get("target")
        if not isinstance(target, dict):
            return args, ""
        element_id = find_element(built, str(target.get("role", "")), str(target.get("name", "")))
        if element_id is None:
            return None, f"element {target.get('role')} '{target.get('name')}' not on screen"
        out = {k: v for k, v in args.items() if k != "target"}
        out["element_id"] = element_id
        return out, ""

    async def _recover(self, step: PlaybookStep, reason: str, built: BuiltObservation) -> tuple[bool, str]:
        """One tool call proposed by the fast model, run through the executor.

        Returns (recovered, refusal_code); refusal_code is set when the executor refused on a guardrail."""
        if self.llm is None or not self.fast_model or not self.recovery_tools:
            return False, ""
        self.recoveries += 1
        action = json.dumps(_redacted_args(step.args), ensure_ascii=False)[:200]
        text = prompts.render_recovery_step(
            step_goal=step.narration or step.tool,
            action=f"{step.tool} {action}",
            error=reason,
            observation_text=built.text,
        )
        try:
            response = await self.llm.complete(
                self.fast_model, [ChatMessage(role="user", content=text.text)], self.recovery_tools
            )
        except Exception as exc:
            log.warning("playbook.recovery_llm_failed", reason=type(exc).__name__)
            return False, ""
        allowed = {t.name for t in self.recovery_tools}
        call = next((tc for tc in response.tool_calls if tc.name in allowed), None)
        if call is None:
            return False, ""
        result = await self.browser.execute(call.name, call.arguments)
        if result.error_code in (c.ErrorCode.FORBIDDEN, c.ErrorCode.NAVIGATION_BLOCKED):
            return False, result.error_code.value
        return result.ok, ""
