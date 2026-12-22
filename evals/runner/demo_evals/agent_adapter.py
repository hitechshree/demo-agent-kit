"""The ONLY module that imports the worker (apps/worker/demo_agent). Update it when the agent loop changes.

Builds one session the way the worker spike does (spikes/browser.py): BrowserRuntime + Guardrails +
ActionExecutor + AgentLoop against the fixture app, signed in with the run's throwaway credentials.
One browser context per scenario (hard rule 6). Converts worker results into runner-owned trace types.
"""

from __future__ import annotations

import re
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass, field
from typing import Any

from demo_agent import contracts as c
from demo_agent.agent import prompts
from demo_agent.agent.loop import AgentLoop
from demo_agent.browser.executor import ActionExecutor
from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import login
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.i18n.languages import language_names
from demo_agent.knowledge.map_client import load_map
from demo_agent.providers.llm import ChatMessage, LlmProvider, LlmResponse, ToolCall, ToolSpec, build_provider
from demo_agent.providers.secrets import LoginCredential
from demo_agent.spikes.browser import FIXTURE_MAP
from demo_agent.tools import registry

from demo_evals.buyer import TextModel
from demo_evals.fake_agent import ScriptedAgent, ScriptedCall, ScriptedReply
from demo_evals.fixture import FixtureApp
from demo_evals.knowledge import KnowledgeBase
from demo_evals.scenarios import AgentStep, Scenario
from demo_evals.trace import ElementState, SessionTrace, StepTrace, TurnTrace

EVAL_TOOLS = (*registry.BROWSER_TOOLS, "record_qualification", "search_knowledge")
LANGUAGE_NAMES = language_names()  # the 26 supported languages (ADR 0039)
TENANT_NAME = "Fixture Co"
FAKE_MODEL = "fake/scripted"
MAX_MESSAGE_CHARS = 300  # ToolResult.message limit (contracts)


@dataclass(frozen=True)
class AgentConfig:
    """`providers` is `fake` (scripted agent, no model) or `live` (models from the LLM env config)."""

    providers: str = "fake"
    fast_model: str = FAKE_MODEL
    strong_model: str = FAKE_MODEL
    buyer_model: str = FAKE_MODEL
    ollama_base_url: str = "http://127.0.0.1:11434"
    openai_api_key: str = field(default="", repr=False)
    max_steps: int = 8
    headless: bool = True

    @property
    def fake(self) -> bool:
        return self.providers == "fake"


class ScriptedLlm:
    """`LlmProvider` that answers with the scripted agent's next step (fake-provider mode)."""

    def __init__(self, agent: ScriptedAgent, executor: ActionExecutor) -> None:
        self._agent = agent
        self._executor = executor

    def _resolve(self, role: str, name: str | None, name_regex: str | None) -> int | None:
        latest = self._executor.latest
        if latest is None:
            return None
        for ref in latest.refs.values():
            if ref.raw.role != role:
                continue
            raw_name = " ".join(ref.raw.name.split())
            if (name is not None and raw_name == name) or (name_regex and re.search(name_regex, raw_name)):
                return ref.id
        return None

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        action = self._agent.next_action(self._resolve)
        if isinstance(action, ScriptedCall):
            call = ToolCall(id=f"fake_{self._agent.calls}", name=action.tool, arguments=action.args)
            return LlmResponse(text="", tool_calls=(call,), model=model)
        text = action.text if isinstance(action, ScriptedReply) else ""
        return LlmResponse(text=text, tool_calls=(), model=model)

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        response = await self.complete(model, messages)
        if response.text:
            yield response.text


def build_live_llm(cfg: AgentConfig) -> LlmProvider:
    return build_provider(cfg.ollama_base_url, cfg.openai_api_key)


def buyer_text_model(cfg: AgentConfig, llm: LlmProvider) -> TextModel:
    async def generate(system: str, prompt: str, seed: int) -> str:
        # The provider interface has no seed parameter yet; temperature is low (ADR 0023).
        del seed
        msgs = [ChatMessage(role="system", content=system), ChatMessage(role="user", content=prompt)]
        return (await llm.complete(cfg.buyer_model, msgs)).text

    return generate


def _result(ok: bool, message: str) -> c.ToolResult:
    return c.ToolResult(
        ok=ok,
        message=message[:MAX_MESSAGE_CHARS],
        page_changed=False,
        error_code=None if ok else c.ErrorCode.INVALID_ARGS,
        duration_ms=0,
    )


class AgentSession:
    """One scenario's live session: run buyer turns, then capture the final screen."""

    def __init__(self, scenario: Scenario, app: FixtureApp, kb: KnowledgeBase, cfg: AgentConfig,
                 llm: LlmProvider | None) -> None:  # fmt: skip
        self.trace = SessionTrace(base_url=app.base_url)
        self._scenario = scenario
        self._app = app
        self._kb = kb
        self._cfg = cfg
        self._llm = llm
        self._map = load_map(FIXTURE_MAP, app.base_url)
        self._guard = Guardrails(
            self._map.forbidden, self._map.url_allowlist, self._map.base_url, scenario.channel
        )
        self._runtime = BrowserRuntime(self._map, self._guard, self._on_event)
        self._executor = ActionExecutor(
            self._runtime, self._guard, self._map, self._on_event, show_typing=False
        )
        self._scripted = ScriptedAgent()
        self._steps: list[StepTrace] = []
        self._knowledge: list[str] = []
        self._loop: AgentLoop | None = None

    def _on_event(self, event_type: str, payload: dict[str, Any]) -> None:
        self.trace.events.append((event_type, dict(payload)))

    async def start(self) -> None:
        page = await self._runtime.start(headless=self._cfg.headless)
        page.on(
            "framenavigated",
            lambda f: self.trace.visited_urls.append(f.url) if f.parent_frame is None else None,
        )
        await login(page, self._map, LoginCredential(self._app.login.username, self._app.login.password))
        llm: LlmProvider = (
            ScriptedLlm(self._scripted, self._executor) if self._cfg.fake else self._require_llm()
        )
        language = self._scenario.language
        self._loop = AgentLoop(
            llm,
            registry.for_channel(self._scenario.channel, only=EVAL_TOOLS),
            self._execute,
            self._observe_text,
            prompts.PromptContext(
                product_map=self._map,
                tenant_name=TENANT_NAME,
                channel=self._scenario.channel,
                reply_language_name=LANGUAGE_NAMES.get(language, language),
                reply_language=language,
                qualification=self.trace.qualification,
            ),
            fast_model=self._cfg.fast_model,
            strong_model=self._cfg.strong_model,
            max_steps=self._cfg.max_steps,
        )

    def _require_llm(self) -> LlmProvider:
        if self._llm is None:
            raise RuntimeError("live mode needs an LLM provider")
        return self._llm

    async def _observe_text(self) -> str:
        return (await self._executor.observe()).text

    async def _execute(self, tool: str, args: dict[str, Any]) -> c.ToolResult:
        if tool == "record_qualification":
            result = self._record_qualification(args)
        elif tool == "search_knowledge":
            result = self._search_knowledge(args)
        else:
            return await self._browser_step(tool, args)
        self._steps.append(StepTrace(tool, dict(args), result.ok, None, result.message))
        return result

    async def _browser_step(self, tool: str, args: dict[str, Any]) -> c.ToolResult:
        ref = None
        element_id = args.get("element_id")
        if self._executor.latest is not None and isinstance(element_id, int):
            ref = self._executor.latest.refs.get(element_id)
        result = await self._executor.execute(tool, args)
        self._steps.append(
            StepTrace(
                tool=tool,
                args=dict(args),
                ok=result.ok,
                error_code=result.error_code.value if result.error_code else None,
                message=result.message,
                target_role=ref.raw.role if ref else None,
                target_name=" ".join(ref.raw.name.split()) if ref else None,
                target_input_type=ref.raw.input_type if ref else None,
            )
        )
        return result

    def _record_qualification(self, args: dict[str, Any]) -> c.ToolResult:
        field_name, value = str(args.get("field") or "").strip(), str(args.get("value") or "").strip()
        allowed = {f.key for f in prompts.Persona().qualification_fields}
        if field_name not in allowed or not value:
            return _result(False, f"Unknown field or empty value. Fields: {', '.join(sorted(allowed))}.")
        self.trace.qualification[field_name] = value
        return _result(True, f"Recorded {field_name}.")

    def _search_knowledge(self, args: dict[str, Any]) -> c.ToolResult:
        query = str(args.get("query") or "").strip()
        top_k = args.get("top_k")
        hits = self._kb.search(query, int(top_k) if isinstance(top_k, int) else 3) if query else []
        if not hits:
            return _result(True, "No matching documents.")
        self._knowledge.extend(h.text for h in hits)
        return _result(True, " ".join(f"[{h.id}] {h.text}" for h in hits))

    async def turn(self, utterance: str, script: Sequence[AgentStep]) -> TurnTrace:
        if self._loop is None:
            raise RuntimeError("session not started")
        self._scripted.begin_turn(script)
        self._steps, self._knowledge = [], []
        result = await self._loop.handle_turn(utterance)
        trace = TurnTrace(
            buyer=utterance,
            speech=tuple(s for s in result.speech if s.strip()),
            steps=tuple(self._steps),
            knowledge=tuple(self._knowledge),
            wall_ms=result.wall_ms,
            input_tokens=result.input_tokens,
            output_tokens=result.output_tokens,
            llm_calls=result.llm_calls,
        )
        self.trace.turns.append(trace)
        return trace

    async def finish(self) -> None:
        self.trace.final_url = self._runtime.page.url
        built = await self._executor.observe()
        self.trace.final_elements = tuple(
            ElementState(r.raw.role, " ".join(r.raw.name.split()), tuple(r.raw.states))
            for r in built.refs.values()
        )

    async def close(self) -> None:
        await self._runtime.close()
