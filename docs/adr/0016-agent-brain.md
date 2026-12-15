# 0016: Agent brain (task 1.6)

Status: accepted
Date: 2026-12-16

## Context
Task 1.6 turns the Phase 0 text-only loop into the production agent brain of 04-worker.md section 9: versioned
prompts, playbook-first turns, speech streamed before tools run, a speech filter for hard rules 8 and 9, model
routing with fallbacks, qualification and lead capture, a summarising history, and all 15 non-meeting tools with
schema validation.

## Decisions
1. **Versioned prompts** (`agent/prompts.py`). Templates live in `agent/prompt_templates/<name>/v<N>.md`
   (demo_system, turn_input, history_summary, meeting_addressed, recovery_step, all v1, text verbatim from
   05-prompts.md). `PROMPT_VERSIONS` pins the version each prompt uses; a change adds a new file and bumps the pin.
   Every render logs `prompt_name@vN` at debug level, and `session.started.prompt_version` carries the full set
   (`demo_system@v1,history_summary@v1,...`). Knowledge chunk titles, headings and text are tag-neutralised before
   they enter `<untrusted_doc>`.
2. **Streaming with tools.** `LlmProvider` keeps `complete` and `stream_text`; adapters that can stream tool calls
   (Ollama, OpenAI-compatible, routing, fake) add `stream()`, which yields `TextDelta`s and then one final
   `LlmResponse` with the tool calls. `stream_events()` falls back to `complete` for providers without it, so the
   protocol did not change for existing fakes. The loop splits deltas into sentences and speaks each one as soon as
   it is complete, so "Let me open the reports." is spoken before the tool runs. `speak` is expected to enqueue (the
   voice pipeline owns playback); the loop awaits it per sentence.
3. **Playbook first** (`agent/playbooks.py`). Utterance and published intents are embedded with the same model
   (`providers/embeddings.py`: Ollama `/api/embed`, OpenAI-compatible `/embeddings`, deterministic fake); intents
   are embedded once per session. Cosine plus 0.05 when a trigger phrase is a case-insensitive substring; threshold
   0.82. Steps address elements by role and accessible name, resolved to ids of the latest observation; arguments
   and `expect` take `{{param}}` values. Every step runs through the action executor, so guardrails apply. A
   FORBIDDEN or NAVIGATION_BLOCKED result is final (no recovery around a guardrail). Otherwise the fast model may
   propose one tool call (prompt `recovery_step`), at most twice per step, then PLAYBOOK_FAILED. On success the fast
   model adds a one-or-two-sentence wrap-up without tools; on failure the free-form loop continues on the strong
   model with the failure summary. Playbook `runs`/`successes` counters at session end are left to the session
   report (task 1.11 / Core.Api), as the spec says "not per step".
4. **Worker context carries playbook steps.** `GET /internal/v1/worker/session` now returns `trigger_phrases`,
   `steps`, `success_check`, `params_schema` and `version` for each published playbook (`PlaybookInfo.to_playbook`).
   Fields are additive; older workers ignore them.
5. **Speech filter** (`agent/speech_filter.py`). Money, percentage and compliance sentences pass only when every
   amount and claim phrase appears in a chunk retrieved in the same turn (digits normalised; phrases compared by
   stem). Offers, negotiation ("special price", "waive", "I can give you") and delivery-date promises are never
   spoken, even if retrieved (hard rule 9); restating a retrieved published price is allowed. A blocked sentence
   becomes the will-confirm line once per turn; later ones are dropped; each emits `speech.filtered` (reason and a
   16-hex SHA-256 prefix of the original, never the text) and `open_question`. Markdown, emojis and URLs are
   stripped ("I'll share the link in the chat."). At most 3 sentences per turn unless the buyer asked for detail.
   Fixed lines (playbook bridge, step-limit and apology lines) bypass the filter.
6. **Routing** (`agent/routing.py`). Fast by default; strong after 2 consecutive non-refusal tool failures, a failed
   playbook, or a request with no matching map page (`feature_matches_page`); back to fast after a successful turn.
   Provider failures go to the per-provider circuit breaker; candidates are the chosen model, then
   `LLM_FALLBACK_MODELS`, skipping providers whose circuit is open. If every candidate fails the agent apologises and the turn ends;
   the session continues.
7. **Qualification and lead capture** (`agent/qualification.py`). Persona fields with confidence (default 0.8,
   clamped), at most one qualification question every 2 turns, offered to the model as a hint after the turn input.
   In the first 30 s the loop extracts name, work email (spoken forms too) and goal, flags free-mail domains and
   emits `lead.captured` with the email masked. The system prompt sees only field values (`prompt_view`), never the
   email. Lead score preview: up to 60 for fields (required x2), +15 work email (+5 free-mail), +10 name, +15 goal.
8. **History** (`agent/history.py`). Last 20 turns verbatim (tool calls compacted to names), older turns folded into a
   summary every 10 turns by the fast model (`history_summary` v1, max 120 words, 30 s timeout). A failed summary
   keeps the previous one and never fails a turn; the summary task runs after the turn and is awaited before the next
   prompt. Budget 24k characters (about 6k tokens).
9. **Tools** (`tools/*.py`, `tools/dispatcher.py`). One module per tool. Browser tools delegate to the action
   executor; the others (run_playbook, search_knowledge, record_qualification, book_meeting, handoff_to_human,
   end_session) work on a `ToolContext`. The dispatcher checks, in order: tool exists, offered in the channel
   (meeting tools answer NOT_AVAILABLE_IN_CHANNEL until task 2.3), arguments valid against the contract JSON Schema
   (`"[12]"` ids normalised first), 10 actions per 5 s, then runs the handler; a handler exception is INTERNAL.
   `tool.call` events redact `text` and `value` arguments to their length. `search_knowledge` codes against a
   `KnowledgeSearch` protocol (task 1.8 supplies `knowledge/rag_client.py`); chunks reach the model inside
   `<untrusted_doc>` within a 10k-character budget and feed the speech filter. Without a calendar integration
   `book_meeting` offers the tenant's booking link.
10. **Compatibility.** `AgentLoop(...)` keeps its Phase 0 constructor; everything new arrives through an optional
    `AgentServices`, so spikes, the eval runner and tests that build the plain loop keep working.

11. **Robustness rules from review.**
    - A provider error after the buyer already heard part of an answer does not fall back to another model
      (that would repeat or contradict it); the turn ends with what was said. Only provider errors feed the
      circuit breaker; a TTS failure is logged and the caption still goes out.
    - A tool or playbook that raises becomes `INTERNAL` / `PLAYBOOK_FAILED`; the turn continues.
    - A turn in which every model failed does not count as a success (no de-escalation).
    - The history summary never blocks a turn: a summary still running is left alone and its turns stay in the
      prompt; at session end it is cancelled after 1 s. An empty assistant turn is stored as "(no reply)".
    - In-turn compaction never drops the turn input that holds the buyer's request.
    - A qualification question counts as asked only when it is actually sent to the model.
12. **Playbook parameters.** A matched playbook that uses `{{param}}` placeholders is not run directly; the model
    calls `run_playbook` with the values. `run` refuses unless the params are exactly the placeholders, each at
    most 200 characters, and valid against `params_schema` when there is one. Recovery may use browser tools only,
    sees typed `text`/`value` arguments only as their length, and a guardrail refusal during recovery ends the
    playbook. Utterance matching has a 1.5 s timeout; on timeout or error the free-form loop runs.
13. **Untrusted text.** Tool result messages (which can quote page labels) are wrapped in `<untrusted_screen>`.
    Tag neutralisation applies NFKC and removes Unicode format characters first, so zero-width or fullwidth
    tricks cannot hide a tag. Qualification values, sample data and the visitor summary in the system prompt are
    neutralised too. Tenant-authored map text (features, talking points) is semi-trusted and is not wrapped.
    `qualification.recorded`, `knowledge.retrieved`, `handoff.requested` and `open_question` events pass their
    text through the email/phone/secret masker (hard rule 12).

14. **Speech filter hardening (review).** Sentences and chunks are NFKC-normalised with format characters removed
    before matching. Spelled English numbers, currency words, per-seat/month rates, "half price", "for free" and
    similar count as price claims; ¥, CHF, AED, R$, ₩ and fullwidth forms are recognised. Each sentence is also
    checked joined to the previous one (reason `cross_sentence`). Limits/quotas, SLAs/uptime and integrations need
    support; roadmap phrases are never spoken (`roadmap_promise`). Support means the number (whole token, same unit)
    and the claim phrases are in the same chunk, and a negating chunk only supports a negated claim.
    Known gaps: spelled numbers in English only; lakh/crore not converted; negation detected only near the phrase;
    integration claims without "with/to/for" are missed. These are listed for the language work in task 3.4.

## Consequences
- The voice pipeline (task 1.7) wires `AgentServices.speak` to TTS and passes the session's `ToolDispatcher.execute`
  as `execute`; until then the spikes use the plain loop.
- Metrics named by task 1.13 for the loop (`turn.latency`, `tool.result.latency_ms`, `llm_first_token_ms` for loop
  calls) are wired in task 1.7, where turn timing is measured end to end.
- Local models are weak at tool use (ADR 0005); the brain's behaviour is verified with fakes, not with live models.
