"""Prompt rendering (docs/build/05-prompts.md). Templates are copied verbatim from the spec.

Templates live in `prompt_templates/<name>/v<N>.md` and render with Jinja2 `StrictUndefined`.
`PROMPT_VERSIONS` pins
the version each prompt uses; a released version is never edited (a change adds `v<N+1>.md` and bumps the
pin).
Every render logs `prompt_name@version`, and `prompt_version()` is the value of
`session.started.prompt_version`.
"""

from __future__ import annotations

import json
import re
import unicodedata
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import structlog
from jinja2 import Environment, FileSystemLoader, StrictUndefined

from demo_agent.i18n.lines import will_confirm_line
from demo_agent.knowledge.map_client import ProductMap

WILL_CONFIRM_EN = (
    "That's a good question. I don't want to guess, so I'll have the team confirm it for you after this demo."
)
log = structlog.get_logger(__name__)

PROMPT_VERSIONS: dict[str, int] = {
    "demo_system": 1,
    "turn_input": 1,
    "history_summary": 1,
    "meeting_addressed": 2,
    "recovery_step": 1,
    "explorer_page_summary": 1,
    "explorer_feature_grouping": 2,
}
# Explorer mode prompts (task 3.1) are not part of a demo session's prompt set.
NON_SESSION_PROMPTS = frozenset({"explorer_page_summary", "explorer_feature_grouping"})
_ENV = Environment(
    loader=FileSystemLoader(Path(__file__).parent / "prompt_templates"),
    undefined=StrictUndefined,
    autoescape=False,  # noqa: S701 - plain-text LLM prompt, not HTML
    keep_trailing_newline=False,
)
_TAG_LIKE = re.compile(r"<(?=\s*/?\s*untrusted_)", re.IGNORECASE)


@dataclass(frozen=True)
class QualificationField:
    key: str
    question: str
    required: bool = False


@dataclass(frozen=True)
class Persona:
    name: str = "Ava"
    tone_description: str = "warm, confident and concise"
    qualification_fields: tuple[QualificationField, ...] = (
        QualificationField("role", "What is your role?", required=True),
        QualificationField("team_size", "How many people would use it?"),
        QualificationField("current_tool", "What do you use today?"),
        QualificationField("timeline", "When are you hoping to have something in place?"),
        QualificationField("budget_authority", "Who else is involved in the decision?"),
    )


@dataclass(frozen=True)
class PromptContext:
    product_map: ProductMap
    tenant_name: str
    channel: str = "widget"
    persona: Persona = Persona()
    visitor_name: str | None = None
    visitor_summary: str = "unknown visitor"
    reply_language_name: str = "English"
    reply_language: str = "en"  # BCP-47; picks lines/<lang>.yaml (ADR 0039)
    minutes_used: int = 0
    max_minutes: int = 30
    qualification: dict[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class RenderedPrompt:
    name: str
    version: int
    text: str

    @property
    def ref(self) -> str:
        return f"{self.name}@v{self.version}"


def render(name: str, **values: Any) -> RenderedPrompt:
    """Render the pinned version of prompt `name` (KeyError for an unknown prompt)."""
    version = PROMPT_VERSIONS[name]
    text = _ENV.get_template(f"{name}/v{version}.md").render(**values)
    log.debug("prompt.rendered", prompt=f"{name}@v{version}")
    return RenderedPrompt(name, version, text)


def prompt_version() -> str:
    """Versions of the prompts a session uses, e.g. `demo_system@v1,turn_input@v1,...` (session.started)."""
    return ",".join(
        f"{name}@v{version}"
        for name, version in sorted(PROMPT_VERSIONS.items())
        if name not in NON_SESSION_PROMPTS
    )


def neutralize_untrusted(text: str) -> str:
    """Stop screen/document text from closing or opening our trust-boundary tags (hard rule 5).

    Matches any case and whitespace inside the tag (`< /UNTRUSTED_screen>`)."""
    return _TAG_LIKE.sub("&lt;", _normalize(text))


def _normalize(text: str) -> str:
    """NFKC and no format characters, so `<\u200buntrusted_doc>` or fullwidth forms cannot hide a tag."""
    folded = unicodedata.normalize("NFKC", text)
    return "".join(ch for ch in folded if unicodedata.category(ch) != "Cf")


def render_system(ctx: PromptContext) -> str:
    m = ctx.product_map
    return render(
        "demo_system",
        persona=ctx.persona,
        tenant={"name": ctx.tenant_name},
        app={"name": m.app_name, "summary": m.app_summary},
        buyer_ref=ctx.visitor_name or "a buyer",
        channel=ctx.channel,
        reply_language_name=ctx.reply_language_name,
        visitor={"name": ctx.visitor_name},
        lines={"will_confirm": will_confirm_line(ctx.reply_language)},
        features=m.features,
        playbooks=m.playbooks,
        sample_data_json=neutralize_untrusted(json.dumps(m.sample_data, ensure_ascii=False)),
        visitor_summary=neutralize_untrusted(ctx.visitor_summary),
        minutes_used=ctx.minutes_used,
        max_minutes=ctx.max_minutes,
        minutes_left=ctx.max_minutes - ctx.minutes_used,
        qualification_json=neutralize_untrusted(json.dumps(ctx.qualification, ensure_ascii=False)[:2000]),
    ).text


def render_turn_input(observation_text: str, utterance: str, knowledge_chunks: tuple[Any, ...] = ()) -> str:
    return render(
        "turn_input",
        observation_text=neutralize_untrusted(observation_text),
        knowledge_chunks=[_neutral_chunk(c) for c in knowledge_chunks],
        utterance=utterance.replace('"', "'"),
    ).text


def _neutral_chunk(chunk: Any) -> dict[str, Any]:
    """Document text is untrusted too (hard rule 5): neutralise tags in title, headings and text."""
    get = chunk.get if isinstance(chunk, dict) else lambda k, d=None: getattr(chunk, k, d)
    return {
        "doc_title": neutralize_untrusted(str(get("doc_title", "") or "")),
        "heading_path": [neutralize_untrusted(str(h)) for h in (get("heading_path", ()) or ())],
        "text": neutralize_untrusted(str(get("text", "") or "")),
    }


STEP_HINT = (
    'The buyer asked: "{utterance}". If the screen now shows what they asked for, reply to the buyer in '
    "one or two sentences and do not call a tool. Otherwise call the next tool."
)


def render_screen_update(observation_text: str, utterance: str) -> str:
    """Observation after a tool step inside the same turn, plus a short reminder of the buyer's request.

    The reminder sits outside the untrusted tags; it stops small models acting past the request (ADR 0009).
    """
    screen = f"<untrusted_screen>\n{neutralize_untrusted(observation_text)}\n</untrusted_screen>"
    return f"{screen}\n{STEP_HINT.format(utterance=utterance.replace(chr(34), chr(39)))}"


def render_meeting_addressed(
    persona_name: str,
    recent: tuple[tuple[str, str], ...],
    seconds_since_agent: int,
    agent_last_text: str,
) -> str:
    """05-prompts.md section 3. `recent` = (speaker, text) pairs, oldest first.

    Names and speech come from participants, so both go inside `<untrusted_transcript>` (hard rule 5)."""
    return render(
        "meeting_addressed",
        persona={"name": persona_name},
        recent=[
            {"speaker": neutralize_untrusted(speaker), "text": neutralize_untrusted(text)}
            for speaker, text in recent
        ],
        seconds_since_agent=seconds_since_agent,
        agent_last_text=agent_last_text,
    ).text


def render_recovery_step(step_goal: str, action: str, error: str, observation_text: str) -> RenderedPrompt:
    """05-prompts.md section 7 (fast model, inside playbooks)."""
    return render(
        "recovery_step",
        step_goal=step_goal,
        action=action,
        error=error,
        observation_text=neutralize_untrusted(observation_text),
    )
