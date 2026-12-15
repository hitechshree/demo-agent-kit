"""Prompt rendering (docs/build/05-prompts.md section 1). Templates are copied verbatim from the spec."""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from jinja2 import Environment, FileSystemLoader, StrictUndefined

from demo_agent.knowledge.map_client import ProductMap

WILL_CONFIRM_EN = (
    "That's a good question. I don't want to guess, so I'll have the team confirm it for you after this demo."
)
_ENV = Environment(
    loader=FileSystemLoader(Path(__file__).parent / "templates"),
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
    minutes_used: int = 0
    max_minutes: int = 30
    qualification: dict[str, Any] = field(default_factory=dict)


def neutralize_untrusted(text: str) -> str:
    """Stop screen/document text from closing or opening our trust-boundary tags (hard rule 5).

    Matches any case and whitespace inside the tag (`< /UNTRUSTED_screen>`)."""
    return _TAG_LIKE.sub("&lt;", text)


def render_system(ctx: PromptContext) -> str:
    m = ctx.product_map
    return _ENV.get_template("demo_system.j2").render(
        persona=ctx.persona,
        tenant={"name": ctx.tenant_name},
        app={"name": m.app_name, "summary": m.app_summary},
        buyer_ref=ctx.visitor_name or "a buyer",
        channel=ctx.channel,
        reply_language_name=ctx.reply_language_name,
        visitor={"name": ctx.visitor_name},
        lines={"will_confirm": WILL_CONFIRM_EN},
        features=m.features,
        playbooks=m.playbooks,
        sample_data_json=json.dumps(m.sample_data, ensure_ascii=False),
        visitor_summary=ctx.visitor_summary,
        minutes_used=ctx.minutes_used,
        max_minutes=ctx.max_minutes,
        minutes_left=ctx.max_minutes - ctx.minutes_used,
        qualification_json=json.dumps(ctx.qualification, ensure_ascii=False),
    )


def render_turn_input(observation_text: str, utterance: str, knowledge_chunks: tuple[Any, ...] = ()) -> str:
    return _ENV.get_template("turn_input.j2").render(
        observation_text=neutralize_untrusted(observation_text),
        knowledge_chunks=knowledge_chunks,
        utterance=utterance.replace('"', "'"),
    )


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
    """05-prompts.md section 3. `recent` = (speaker, text) pairs, oldest first."""
    return _ENV.get_template("meeting_addressed.j2").render(
        persona={"name": persona_name},
        recent=[{"speaker": speaker, "text": text} for speaker, text in recent],
        seconds_since_agent=seconds_since_agent,
        agent_last_text=agent_last_text,
    )
