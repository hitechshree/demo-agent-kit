"""Agent loop for one buyer turn (04-worker.md section 9).

Order per turn:
1. Lead capture (first 30 s) and qualification bookkeeping.
2. Playbook first: a published playbook matching the utterance (cosine >= threshold) runs deterministically;
   on success the fast model adds a one-sentence wrap-up without tools. On failure the free-form loop
   continues with the failure as context, on the strong model.
3. Free-form: up to `max_steps` model calls. Each call streams; every complete sentence passes the speech
   filter and is spoken at once, so speech starts before the tool runs. One tool call per step, through the
   tool dispatcher (schema validation, channel check, guardrails in the executor). Then the screen is
   observed again.
4. History: the turn is folded into `History` (20 turns verbatim, summary every 10 turns).

Every collaborator except the LLM, tool execution and observation is optional, so tests and spikes can
run the plain loop (as in task 0.5).
"""

from __future__ import annotations

import asyncio
import contextlib
import dataclasses
import hashlib
import json
import re
import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from typing import Any

import structlog

from demo_agent import contracts as c
from demo_agent.agent import prompts
from demo_agent.agent.history import History
from demo_agent.agent.lines import EN, Lines
from demo_agent.agent.playbooks import (
    PlaybookMatch,
    PlaybookMatcher,
    PlaybookResult,
    PlaybookRunner,
    placeholders,
)
from demo_agent.agent.qualification import Qualification
from demo_agent.agent.routing import ModelRouter, feature_matches_page
from demo_agent.agent.speech_filter import SpeechFilter
from demo_agent.providers.llm import (
    ChatMessage,
    LlmProvider,
    LlmResponse,
    TextDelta,
    ToolCall,
    ToolSpec,
    stream_events,
)
from demo_agent.telemetry.redact import mask_email, redact_text

log = structlog.get_logger(__name__)

ESCALATE_AFTER_FAILURES = 2
HISTORY_TURNS = 20
LEAD_CAPTURE_WINDOW_S = 30.0
TOO_MANY_STEPS_LINE = EN.too_many_steps
LLM_UNAVAILABLE_LINE = EN.llm_unavailable
PLAYBOOK_BRIDGE_LINE = EN.playbook_bridge
INTERRUPTED_MARK = "(interrupted by the buyer)"
REFUSAL_CODES = frozenset({c.ErrorCode.FORBIDDEN, c.ErrorCode.NAVIGATION_BLOCKED, c.ErrorCode.PASSWORD_FIELD})
_SCREEN_OMITTED = "<untrusted_screen>(older screen omitted)</untrusted_screen>"
# Older in-turn screens are dropped only past this size: rewriting earlier messages defeats the prefix cache.
TURN_BUDGET_CHARS = 16_000
# Knowledge chunks shown to the model in one turn (2.5k tokens ~ 10k chars, 04-worker.md section 9).
KNOWLEDGE_BUDGET_CHARS = 10_000
# Embedding the utterance must not hold up the turn for long; past this the free-form loop runs.
PLAYBOOK_MATCH_TIMEOUT_S = 1.5
# A history summary still running at session end is cancelled after this long.
SUMMARY_CLOSE_TIMEOUT_S = 1.0
# Small models often announce an action ("I'll open the reports") and stop without calling a tool.
# Up to MAX_NUDGES per turn ask them to act (ADR 0009). Disabled with ACTION_NUDGE=0.
MAX_NUDGES = 3
ANNOUNCED_ACTION = re.compile(
    r"\b(i'll|i will|let me|let's|i'm going to|i am going to|opening|taking you|i can show)\b", re.IGNORECASE
)
NUDGE = (
    "You said what you will do but did not call a tool. If an action is needed, call the tool now. "
    "If no action is needed, reply to the buyer."
)
WRAP_UP = (
    "The demo steps for the buyer's request ran: {summary} In one or two short sentences, tell the buyer "
    "what is on screen now and ask one question about what they want to see next. Do not call tools."
)
PLAYBOOK_FAILED_CONTEXT = (
    "A scripted demo path failed ({summary}). Continue with tools from the current screen."
)
QUALIFY_HINT = "If it fits naturally after answering, you may ask this one qualification question: {question}"

SCREEN_UNAVAILABLE = "SCREEN: unavailable (the page could not be read). Call observe or try navigate."
SKIPPED_RESULT = c.ToolResult(
    ok=False,
    message="Not run: one tool per step. The screen may have changed; use ids from the new observation.",
    page_changed=False,
    error_code=c.ErrorCode.INVALID_ARGS,
    duration_ms=0,
)

ExecuteTool = Callable[[str, dict[str, Any]], Awaitable[c.ToolResult]]
Observe = Callable[[], Awaitable[str]]
Speak = Callable[[str], Awaitable[None]]
OnSpeech = Speak  # per-turn speech hook (task 0.10 voice bridge)
EventSink = Callable[[str, dict[str, Any]], None]


@dataclass(frozen=True)
class LlmCall:
    """One successful model call of a turn: for `llm_first_token_ms` and the usage meter."""

    model: str
    first_token_ms: int
    first_token_at_ns: int  # time.monotonic_ns() of the first streamed event
    input_tokens: int
    output_tokens: int


@dataclass(frozen=True)
class StepRecord:
    tool: str
    args: dict[str, Any]
    result: c.ToolResult
    model: str


@dataclass(frozen=True)
class TurnResult:
    speech: tuple[str, ...]
    steps: tuple[StepRecord, ...]
    llm_calls: int
    input_tokens: int
    output_tokens: int
    wall_ms: int
    escalated: bool
    hit_step_limit: bool
    playbook_id: str | None = None
    playbook_ok: bool | None = None
    filtered: int = 0
    end_reason: str | None = None
    first_speech_ms: int | None = None


@dataclass
class AgentState:
    """Mutable per-session state owned by one AgentLoop (used when no ModelRouter/History is given)."""

    history: list[ChatMessage] = field(default_factory=list)
    consecutive_failures: int = 0
    use_strong: bool = False
    turn_index: int = 0


class _ProviderError(Exception):
    """An LLM provider call failed (network, HTTP, timeout, incomplete stream)."""

    def __init__(self, kind: str) -> None:
        super().__init__(kind)
        self.kind = kind


@dataclass
class _Turn:
    """Accumulators for one turn."""

    utterance: str
    started_ns: int
    speech: list[str] = field(default_factory=list)
    steps: list[StepRecord] = field(default_factory=list)
    calls: int = 0
    tokens_in: int = 0
    tokens_out: int = 0
    filtered: int = 0
    escalated: bool = False
    first_speech_ms: int | None = None
    llm_failed: bool = False
    first_token_ms: int = 0
    first_token_at_ns: int = 0
    on_speech: OnSpeech | None = None


@dataclass
class AgentServices:
    """Optional collaborators of the loop. Defaults give the plain task 0.5 loop."""

    speak: Speak | None = None
    emit: EventSink | None = None
    speech_filter: SpeechFilter | None = None
    router: ModelRouter | None = None
    history: History | None = None
    playbook_matcher: PlaybookMatcher | None = None
    playbook_runner: PlaybookRunner | None = None
    qualification: Qualification | None = None
    retrieved_texts: Callable[[], Sequence[str]] | None = None
    end_reason: Callable[[], str | None] | None = None
    on_turn_start: Callable[[], None] | None = None
    # Task 1.7: fixed lines in the reply language, per-call LLM timing/usage, and the speech the buyer
    # actually heard before a barge-in (the cut text that goes into history).
    lines: Callable[[], Lines] | None = None
    on_llm_call: Callable[[LlmCall], None] | None = None
    heard: Callable[[], str] | None = None


def tool_result_text(result: c.ToolResult) -> str:
    status = "ok" if result.ok else f"failed {result.error_code.value if result.error_code else ''}".strip()
    # Messages can quote page text (names, headings, option labels): neutralize trust-boundary tags too.
    body = json.dumps({"status": status, "page_changed": result.page_changed}, ensure_ascii=False)
    message = prompts.neutralize_untrusted(result.message).strip()
    if message:  # may quote element names and labels from the page: untrusted (hard rule 5)
        body = f"{body}\n<untrusted_screen>\n{message}\n</untrusted_screen>"
    chunks = _chunks_of(result)
    if not chunks:
        return body
    return f"{body}\n{_untrusted_docs(chunks)}"


def _chunks_of(result: c.ToolResult) -> list[dict[str, Any]]:
    data = result.data if isinstance(result.data, dict) else None
    chunks = data.get("chunks") if data else None
    return [ch for ch in chunks if isinstance(ch, dict)] if isinstance(chunks, list) else []


def _untrusted_docs(chunks: Sequence[dict[str, Any]]) -> str:
    """Retrieved chunks inside `<untrusted_doc>` (hard rule 5), within the knowledge budget."""
    parts: list[str] = []
    used = 0
    for i, ch in enumerate(chunks, start=1):
        heading = " > ".join(str(h) for h in ch.get("heading_path") or [])
        text = f"[doc {i}: {ch.get('doc_title', '')} > {heading}]\n{ch.get('text', '')}"
        text = prompts.neutralize_untrusted(text)
        if used + len(text) > KNOWLEDGE_BUDGET_CHARS:
            break
        parts.append(text)
        used += len(text)
    return "<untrusted_doc>\n" + "\n".join(parts) + "\n</untrusted_doc>"


class AgentLoop:
    def __init__(
        self,
        llm: LlmProvider,
        tools: Sequence[ToolSpec],
        execute: ExecuteTool,
        observe: Observe,
        ctx: prompts.PromptContext,
        fast_model: str,
        strong_model: str,
        max_steps: int = 8,
        action_nudge: bool = True,
        services: AgentServices | None = None,
    ) -> None:
        self._llm = llm
        self._tools = tuple(tools)
        self._tool_names = frozenset(t.name for t in tools)
        self._execute = execute
        self._observe = observe
        self._ctx = ctx
        self._fast = fast_model
        self._strong = strong_model
        self._max_steps = max_steps
        self._action_nudge = action_nudge
        self._svc = services or AgentServices()
        self._started_ns = time.monotonic_ns()
        self._summary_task: asyncio.Task[bool] | None = None
        self.state = AgentState()

    # ------------------------------------------------------------------ turn

    async def handle_turn(self, utterance: str, on_speech: OnSpeech | None = None) -> TurnResult:
        """`on_speech` gets each spoken line as soon as it is produced, before its tool runs, so a voice
        session can say "Opening the invoices" while the page loads."""
        t = _Turn(utterance=utterance, started_ns=time.monotonic_ns(), on_speech=on_speech)
        try:
            return await self._handle(t)
        except asyncio.CancelledError:
            # Barge-in: the browser keeps its state; history keeps what the buyer heard, marked as cut.
            self._remember_interrupted(t)
            raise

    async def _handle(self, t: _Turn) -> TurnResult:
        utterance = t.utterance
        await self._settle_summary()
        self._begin_turn(utterance)
        hint = self._qualification_hint()
        playbook_id: str | None = None
        playbook_ok: bool | None = None
        extra: list[ChatMessage] = []
        if (match := await self._match_playbook(utterance)) is not None:
            playbook_id = match.playbook.id
            playbook_ok, extra = await self._run_playbook(t, match)
        hit_limit = False
        if not playbook_ok:
            if self._svc.router is not None and playbook_id is None:
                was = self._svc.router.escalated
                self._svc.router.note_needs_navigation(feature_matches_page(self._ctx.product_map, utterance))
                t.escalated |= self._svc.router.escalated and not was
            hit_limit = await self._free_form(t, extra, hint)
        if hit_limit:
            await self._say(t, self._lines().too_many_steps, filtered=False)
        elif not t.llm_failed:
            self._note_success()
        self._remember(t)
        self.state.turn_index += 1
        return TurnResult(
            speech=tuple(t.speech),
            steps=tuple(t.steps),
            llm_calls=t.calls,
            input_tokens=t.tokens_in,
            output_tokens=t.tokens_out,
            wall_ms=(time.monotonic_ns() - t.started_ns) // 1_000_000,
            escalated=t.escalated,
            hit_step_limit=hit_limit,
            playbook_id=playbook_id,
            playbook_ok=playbook_ok,
            filtered=t.filtered,
            end_reason=self._svc.end_reason() if self._svc.end_reason else None,
            first_speech_ms=t.first_speech_ms,
        )

    def _begin_turn(self, utterance: str) -> None:
        svc = self._svc
        if svc.on_turn_start is not None:
            svc.on_turn_start()
        if svc.speech_filter is not None:
            svc.speech_filter.new_turn(())
        q = svc.qualification
        if q is None:
            return
        in_window = (time.monotonic_ns() - self._started_ns) / 1e9 <= LEAD_CAPTURE_WINDOW_S
        if in_window and q.capture_from_utterance(utterance):
            self._emit("lead.captured", _lead_payload(q))
        self._ctx = dataclasses.replace(
            self._ctx,
            visitor_name=self._ctx.visitor_name or q.visitor_name,
            qualification=q.prompt_view(),
            minutes_used=int((time.monotonic_ns() - self._started_ns) / 60e9),
        )

    def _qualification_hint(self) -> str | None:
        q = self._svc.qualification
        if q is None or not q.may_ask(self.state.turn_index, buyer_question_unanswered=False):
            return None
        field_ = q.next_field()
        if field_ is None:
            return None
        return QUALIFY_HINT.format(question=field_.question)  # counted as asked only once it is sent

    # ------------------------------------------------------------- playbooks

    async def _match_playbook(self, utterance: str) -> PlaybookMatch | None:
        if self._svc.playbook_matcher is None or self._svc.playbook_runner is None:
            return None
        try:
            match = await asyncio.wait_for(
                self._svc.playbook_matcher.match(utterance), PLAYBOOK_MATCH_TIMEOUT_S
            )
        except Exception as exc:  # matching is an optimisation: fall back to the free-form loop
            log.warning("agent.playbook_match_failed", error=type(exc).__name__)
            return None
        if match is not None and placeholders(match.playbook):
            return None  # needs values from the buyer: the model calls run_playbook with params instead
        return match

    async def _run_playbook(self, t: _Turn, match: PlaybookMatch) -> tuple[bool, list[ChatMessage]]:
        runner = self._svc.playbook_runner
        assert runner is not None
        await self._say(t, self._lines().playbook_bridge, filtered=False)
        try:
            result = await runner.run(match.playbook)
        except Exception as exc:  # e.g. the browser crashed mid-playbook: continue free-form
            log.warning("agent.playbook_crashed", playbook_id=match.playbook.id, error=type(exc).__name__)
            summary = f"Playbook '{match.playbook.intent}' failed: internal error."
            result = PlaybookResult(False, match.playbook.id, 0, 0, "internal error", summary)
        record = StepRecord("run_playbook", {"playbook_id": result.playbook_id}, _playbook_result(result),
                            "playbook")  # fmt: skip
        t.steps.append(record)
        if not result.ok:
            if self._svc.router is not None:
                self._svc.router.note_playbook_failed()
            else:
                self.state.use_strong = self._strong != self._fast
            t.escalated = True
            context = PLAYBOOK_FAILED_CONTEXT.format(summary=result.summary)
            return False, [ChatMessage(role="user", content=context)]
        screen = await self._safe_observe()
        messages = [
            self._system(),
            *self._history(),
            ChatMessage(role="user", content=prompts.render_turn_input(screen, t.utterance)),
            ChatMessage(role="user", content=WRAP_UP.format(summary=result.summary)),
        ]
        response = await self._stream_call(t, messages, (), self._fast)
        if response is None:
            t.llm_failed = True
            await self._say(t, self._lines().llm_unavailable, filtered=False)
        return True, []

    # ------------------------------------------------------------- free form

    async def _free_form(self, t: _Turn, extra: Sequence[ChatMessage], hint: str | None) -> bool:
        """Returns True when the step limit was reached."""
        screen = await self._safe_observe()
        first = prompts.render_turn_input(screen, t.utterance)
        if hint:
            first = f"{first}\n{hint}"
            if self._svc.qualification is not None:
                self._svc.qualification.note_asked(self.state.turn_index)
        turn: list[ChatMessage] = [*extra, ChatMessage(role="user", content=first)]
        nudges = 0
        for step in range(self._max_steps):
            model = self._model()
            response = await self._stream_call(
                t, [self._system(), *self._history(), *turn], self._tools, model
            )
            if response is None:
                t.llm_failed = True
                await self._say(t, self._lines().llm_unavailable, filtered=False)
                return False
            if not response.tool_calls:
                turn.append(ChatMessage(role="assistant", content=response.text))
                if self._should_nudge(response.text, nudges, step):
                    nudges += 1
                    turn.append(ChatMessage(role="user", content=NUDGE))
                    continue
                return False
            turn.append(ChatMessage(role="assistant", content=response.text, tool_calls=response.tool_calls))
            # One tool per step: the first action re-observes and renumbers element ids, so later calls in the
            # same response would point at different elements. They are answered without running.
            head, *rest = response.tool_calls
            result = await self._run_tool(head)
            t.steps.append(StepRecord(head.name, head.arguments, result, model))
            turn.append(ChatMessage(role="tool", content=tool_result_text(result), tool_call_id=head.id,
                                    name=head.name))  # fmt: skip
            t.escalated |= self._note_result(result)
            for skipped in rest:
                turn.append(ChatMessage(role="tool", content=tool_result_text(SKIPPED_RESULT),
                                        tool_call_id=skipped.id, name=skipped.name))  # fmt: skip
            if self._svc.end_reason is not None and self._svc.end_reason():
                return False
            if sum(len(m.content) for m in turn) > TURN_BUDGET_CHARS:
                turn = self._compact_screens(turn)
            screen = await self._safe_observe()
            turn.append(ChatMessage(role="user", content=prompts.render_screen_update(screen, t.utterance)))
        return True

    async def _stream_call(
        self, t: _Turn, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec], model: str
    ) -> LlmResponse | None:
        """Stream one model call, speaking each sentence at once; tries fallbacks on provider failure."""
        for candidate in self._candidates(model):
            spoken_before = len(t.speech)
            try:
                response = await self._stream_once(t, candidate, messages, tools)
            except _ProviderError as exc:
                log.warning("agent.llm_failed", model=candidate, error=exc.kind)
                self._note_llm(candidate, ok=False)
                if len(t.speech) > spoken_before:
                    # The buyer already heard part of this answer: a fallback would repeat or contradict it.
                    t.llm_failed = True
                    return LlmResponse(
                        text=" ".join(t.speech[spoken_before:]), tool_calls=(), model=candidate
                    )
                continue
            self._note_llm(candidate, ok=True)
            if self._svc.on_llm_call is not None:
                self._svc.on_llm_call(
                    LlmCall(
                        candidate,
                        t.first_token_ms,
                        t.first_token_at_ns,
                        response.input_tokens,
                        response.output_tokens,
                    )
                )
            t.calls += 1
            t.tokens_in += response.input_tokens
            t.tokens_out += response.output_tokens
            return response
        return None

    async def _stream_once(
        self, t: _Turn, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec]
    ) -> LlmResponse:
        buffer = ""
        final: LlmResponse | None = None
        spoke = False
        asked_ns = time.monotonic_ns()
        first = True
        events = stream_events(self._llm, model, messages, tools).__aiter__()
        while True:
            try:
                event = await events.__anext__()
            except StopAsyncIteration:
                break
            except Exception as exc:  # only provider errors count against the provider
                raise _ProviderError(type(exc).__name__) from exc
            if first:
                first = False
                t.first_token_at_ns = time.monotonic_ns()
                t.first_token_ms = (t.first_token_at_ns - asked_ns) // 1_000_000
            if isinstance(event, TextDelta):
                buffer += event.text
                sentences, buffer = self._split(buffer)
                for sentence in sentences:
                    spoke = True
                    await self._say(t, sentence)
            else:
                final = event
        if buffer.strip():
            spoke = True
            await self._say(t, buffer)
        if final is None:
            raise _ProviderError("IncompleteStream")
        if not spoke and final.text.strip():
            await self._say(t, final.text)
        return final

    def _split(self, buffer: str) -> tuple[list[str], str]:
        if self._svc.speech_filter is not None:
            return self._svc.speech_filter.split_sentences(buffer)
        return _split_sentences(buffer)

    async def _say(self, t: _Turn, text: str, filtered: bool = True) -> None:
        text = text.strip()
        if not text:
            return
        sf = self._svc.speech_filter
        if filtered and sf is not None:
            if self._svc.retrieved_texts is not None:
                sf.add_retrieved(self._svc.retrieved_texts())
            outcome = sf.apply(text)
            if outcome.filtered:
                t.filtered += 1
                self._emit("speech.filtered", {"reason": ",".join(outcome.reasons),
                                               "original_hash": _hash(text)})  # fmt: skip
                if outcome.open_question:
                    self._emit("open_question", {"text": redact_text(outcome.open_question)[:300]})
            text = outcome.text.strip()
            if not text:
                return
        if t.first_speech_ms is None:
            t.first_speech_ms = (time.monotonic_ns() - t.started_ns) // 1_000_000
        t.speech.append(text)
        if t.on_speech is not None:
            try:
                await t.on_speech(text)
            except Exception as exc:  # a failing speech hook must not end the turn either
                log.warning("agent.on_speech_failed", error=type(exc).__name__)
        if self._svc.speak is not None:
            try:
                await self._svc.speak(text)
            except Exception as exc:  # a TTS hiccup must not end the turn; the caption is still sent
                log.warning("agent.speak_failed", error=type(exc).__name__)

    def _lines(self) -> Lines:
        return self._svc.lines() if self._svc.lines is not None else EN

    def set_reply_language(self, language_name: str) -> None:
        """Mid-session language switch: the `reply_language` prompt variable (04-worker.md section 10)."""
        self._ctx = dataclasses.replace(self._ctx, reply_language_name=language_name)

    # --------------------------------------------------------------- routing

    def _model(self) -> str:
        if self._svc.router is not None:
            return self._svc.router.choose()
        return self._strong if self.state.use_strong else self._fast

    def _candidates(self, model: str) -> list[str]:
        if self._svc.router is None:
            return [model]
        rest = [m for m in self._svc.router.candidates() if m != model]
        return [model, *rest]

    def _note_llm(self, model: str, ok: bool) -> None:
        if self._svc.router is not None:
            self._svc.router.note_llm_result(model, ok)

    def _note_result(self, result: c.ToolResult) -> bool:
        """Returns True when this result switched the session to the strong model."""
        refusal = result.error_code in REFUSAL_CODES
        if self._svc.router is not None:
            before = self._svc.router.escalated
            self._svc.router.note_tool_result(result.ok, refusal)
            return self._svc.router.escalated and not before
        if result.ok or refusal:
            self.state.consecutive_failures = 0
            return False
        self.state.consecutive_failures += 1
        if self.state.consecutive_failures >= ESCALATE_AFTER_FAILURES and not self.state.use_strong:
            self.state.use_strong = self._strong != self._fast
            return self.state.use_strong
        return False

    def _note_success(self) -> None:
        if self._svc.router is not None:
            self._svc.router.note_turn_succeeded()
        self.state.consecutive_failures = 0
        self.state.use_strong = False

    # ----------------------------------------------------------------- tools

    async def _safe_observe(self) -> str:
        """An observation failure must not end the session; the model is told the screen is unavailable."""
        try:
            return await self._observe()
        except Exception as exc:  # any page/JS failure
            log.warning("agent.observe_failed", error=type(exc).__name__)
            return SCREEN_UNAVAILABLE

    def _should_nudge(self, text: str, nudges: int, step: int) -> bool:
        return (
            self._action_nudge
            and nudges < MAX_NUDGES
            and step < self._max_steps - 1
            and ANNOUNCED_ACTION.search(text) is not None
        )

    async def _run_tool(self, call: ToolCall) -> c.ToolResult:
        if call.name not in self._tool_names:
            return _invalid(f"Tool {call.name or '(none)'} is not available here. Use only the listed tools.")
        if "__invalid_json__" in call.arguments:
            return _invalid("Arguments were not valid JSON.")
        try:
            return await self._execute(call.name, call.arguments)
        except Exception as exc:  # the turn goes on; the model hears that the action failed
            log.warning("agent.tool_crashed", tool=call.name, error=type(exc).__name__)
            return c.ToolResult(ok=False, message="The action failed unexpectedly.", page_changed=False,
                                error_code=c.ErrorCode.INTERNAL, duration_ms=0)  # fmt: skip

    # --------------------------------------------------------------- context

    def _system(self) -> ChatMessage:
        return ChatMessage(role="system", content=prompts.render_system(self._ctx))

    @staticmethod
    def _compact_screens(turn: list[ChatMessage]) -> list[ChatMessage]:
        """Keep only the newest observation verbatim (context budget, 04-worker.md section 9)."""
        out: list[ChatMessage] = []
        first_input = next((i for i, m in enumerate(turn) if m.role == "user"
                            and m.content.startswith("<untrusted_screen>")), -1)  # fmt: skip
        for i, m in enumerate(turn):
            # The turn input carries the buyer's request: never drop it.
            if i != first_input and m.role == "user" and m.content.startswith("<untrusted_screen>"):
                out.append(ChatMessage(role="user", content=_SCREEN_OMITTED))
            else:
                out.append(m)
        return out

    def _history(self) -> list[ChatMessage]:
        if self._svc.history is not None:
            return self._svc.history.messages()
        return self.state.history[-HISTORY_TURNS * 2 :]

    def _remember(self, t: _Turn) -> None:
        actions = [s.tool for s in t.steps]
        spoken = " ".join(t.speech)
        if self._svc.history is not None:
            self._svc.history.add_turn(t.utterance, spoken, actions)
            if self._summary_task is None and self._svc.history.due():
                self._summary_task = asyncio.create_task(self._svc.history.maybe_summarise())
            return
        summary = f"[actions: {', '.join(actions)}] {spoken}" if actions else spoken
        self.state.history.extend(
            [ChatMessage(role="user", content=f'Buyer said: "{t.utterance}"'),
             ChatMessage(role="assistant", content=summary.strip())]
        )  # fmt: skip

    def reply_interrupted(self, heard: str) -> None:
        """The buyer cut the reply off after `handle_turn` returned (speech was still playing): history keeps
        only what was heard."""
        text = f"{heard} {INTERRUPTED_MARK}".strip()
        if self._svc.history is not None:
            self._svc.history.amend_last_reply(text)
        elif len(self.state.history) >= 2 and self.state.history[-1].role == "assistant":
            self.state.history[-1] = ChatMessage(role="assistant", content=text)

    def _remember_interrupted(self, t: _Turn) -> None:
        heard = self._svc.heard() if self._svc.heard is not None else " ".join(t.speech)
        t.speech = [f"{heard} {INTERRUPTED_MARK}".strip()]
        try:
            self._remember(t)
        except Exception as exc:  # history must never block the next turn
            log.warning("agent.remember_interrupted_failed", error=type(exc).__name__)
        self.state.turn_index += 1

    async def _settle_summary(self) -> None:
        """Collect a finished background summary. A summary still running is left alone: the next turn
        never waits for it (the unfolded turns stay in the prompt until it lands)."""
        task = self._summary_task
        if task is None or not task.done():
            return
        self._summary_task = None
        if not task.cancelled() and (exc := task.exception()) is not None:
            log.warning("agent.summary_failed", error=type(exc).__name__)

    async def aclose(self) -> None:
        task, self._summary_task = self._summary_task, None
        if task is None:
            return
        if not task.done():
            task.cancel()
        with contextlib.suppress(asyncio.CancelledError, Exception):
            await asyncio.wait_for(task, SUMMARY_CLOSE_TIMEOUT_S)

    def _emit(self, event: str, payload: dict[str, Any]) -> None:
        if self._svc.emit is not None:
            self._svc.emit(event, payload)


_SENTENCE_END = re.compile(r"(?<=[.!?।])\s+")


def _split_sentences(buffer: str) -> tuple[list[str], str]:
    parts = _SENTENCE_END.split(buffer)
    return [p for p in parts[:-1] if p.strip()], parts[-1]


def _invalid(message: str) -> c.ToolResult:
    return c.ToolResult(ok=False, message=message, page_changed=False, error_code=c.ErrorCode.INVALID_ARGS,
                        duration_ms=0)  # fmt: skip


def _playbook_result(result: Any) -> c.ToolResult:
    return c.ToolResult(
        ok=bool(result.ok),
        message=str(result.summary)[:300],
        page_changed=True,
        error_code=None if result.ok else c.ErrorCode.PLAYBOOK_FAILED,
        duration_ms=0,
    )


def _hash(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()[:16]


def _lead_payload(q: Qualification) -> dict[str, Any]:
    """`lead.captured` payload: the email is masked (hard rule 12)."""
    return {
        "name": q.visitor_name,
        "email_masked": mask_email(q.visitor_email) if q.visitor_email else None,
        "goal": q.goal,
        "free_mail": q.free_mail,
    }
