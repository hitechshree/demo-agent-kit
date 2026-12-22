# 0030: Voice production (task 1.7)

Status: accepted
Date: 2026-12-16

## Context
Task 1.7 turns the Phase 0 voice spike and the task 1.6 agent brain into the production live session: room audio
-> STT -> turn taking -> `AgentLoop.handle_turn` -> TTS, with fillers, language switching, a text chat path
through the same loop, barge-in, and the latency spans, metrics and `turn.latency` events of 04-worker.md
sections 10 and 11. An audit also found that the task 1.5 recovery pieces were not used in live sessions.

## Decisions
1. **Assembly.** `session/live_agent.py` (`start_live_agent`, `AgentSetup`, `Providers`) builds one session's
   agent from factories; `session/live_factory.py` fills them from `WorkerSettings` (Ollama LLM, Ollama/OpenAI
   embeddings, Vosk/Whisper + Piper/Kokoro, Silero VAD, LiveKit turn detector, `HttpRagClient` with the session's
   worker JWT). `Worker._prepare` calls `start_agent(AgentSetup)` on runners that implement `AgentHost`, right after
   `join`, still inside the `assigned` budget; a failure ends the session with `AGENT_FAILED`. The setup carries an
   `ActionExecutor`, the event batcher's `record`, the usage meter, and re-login closures.
2. **Brain** (`session/brain.py`): `AgentServices` fully populated (speech filter with the persona-language
   will-confirm line, `ModelRouter(fast, strong, LLM_FALLBACK_MODELS)`, `History`, `PlaybookMatcher/Runner` over the
   context playbooks when an embedder is configured, `Qualification` from the persona's qualification fields,
   `SessionControl.retrieved_texts`, `end_reason`). `execute` is `ToolDispatcher.execute` in a `tool.<name>` span,
   shielded so a barge-in never cancels a browser action half way. The booking link comes from the persona.
3. **Conversation** (`session/conversation.py`) owns turns. A new turn (voice or chat) first cuts the running one:
   TTS stopped, `utterance.interrupted {spoken_chars,total_chars}`, the loop task cancelled; the loop then stores
   only what the buyer heard plus `(interrupted by the buyer)` in history. Sentences are captioned on the
   `captions` topic as they are queued on the TTS.
4. **LiveKit voice** (`voice/livekit_voice.py`): an `AgentSession` without an LLM; `DemoTurnAgent.on_user_turn_completed`
   hands the transcript to the conversation and raises `StopResponse`. Speech goes through `session.say`;
   LiveKit's own interruption marks barge-in; we stop every queued handle. `VOICE_PREEMPTIVE` therefore only
   affects the spikes.
5. **Chat path.** `chat` data packets from the visitor (plain UTF-8 or `{text}`) run the same `handle_turn`. The reply
   is sent back on `chat` and captioned, and also spoken unless the widget muted the speaker
   (`telemetry {type: speaker, muted}`), per 04-worker.md section 10 ("both spoken (unless muted) and sent as text").
6. **Fillers** are synthesised per supported session language at session start in the background (`FillerCache`);
   one plays when the first answer audio is later than `FILLER_DELAY_MS`.
7. **Languages.** Supported = persona languages that the voice supports (`VOICE_LANGUAGES`), the session language
   first. Switch on the widget language picker at once, or on script detection (Devanagari -> hi, Latin -> en) /
   STT language after one long or two short utterances. A switch changes STT language (the local stream reopens at
   the next utterance boundary), TTS voice, the reply-language instruction of the system prompt, the fixed lines
   (`agent/lines.py`, EN and HI) and the will-confirm line, and emits `language.switched`. Hinglish in Latin script
   stays English. Persona voice settings (voice_id, speed) are not applied to local engines.
8. **Latency.** `telemetry/turn_timing.py` keeps a `TurnTimeline` per turn and writes a `turn` span with child spans
   `vad.eos`, `stt.final`, `llm.first_token`, `tts.first_audio` (explicit monotonic times), plus `observe` and
   `tool.<name>` spans. `turn.latency` (voice turns only, so `voice_turn_latency_ms` stays a voice metric) carries
   `eos_to_stt_ms`, `stt_to_llm_first_token_ms`, `llm_to_tts_first_audio_ms`, `total_ms`, `filler`; a filler counts
   as first audio for `total_ms`, the answer audio for `llm_to_tts_first_audio_ms`. Metrics fed: `llm_first_token_ms`
   (every loop LLM call), `tts_first_audio_ms`, `observation_build_ms`, `provider_circuit_open`. `tool.result` carries
   event-level `latency_ms`. `UsageMeter` gets LLM tokens, STT seconds and TTS characters.
9. **Recovery wiring (lead's audit).** `ModelRouter` uses `CircuitBreaker(metrics=...)`, so `provider_circuit_open`
   fires. `FirstTokenTimeout` (4 s, section 14) turns a stalled stream into a failure the router falls back from.
   `reconnect` (0.2/0.5/1/2 s) wraps the voice pipeline start; if it never starts the session continues text-only.
   `TtsHealth` switches to captions with a one-time notice after TTS errors. `with_relogin` wraps browser actions:
   after a failed or page-changing result the page is checked with `needs_login`; if expired the credential is read
   again from the secret store, `login` runs silently, the action is retried once and the credential is dropped.
   `LlmGuard` is not used in the loop (the router already covers breaker and fallback).
   Browser crash: `session/browser_watch.py` (`BrowserWatch`) keeps the signed-in storage state taken right
   after sign-in (memory only) and watches the page (`crash` event or closed page); `ReloginBrowser` checks it
   before every observation/action and after every action. A crash runs `recovery.recover_browser`: "One moment,
   reloading" (localised fixed line), `restart_context(saved state)` (a silent re-login when there is no saved
   state or it expired), then the last URL the agent was on. The action that hit the crash is not replayed (it
   may have half run); the model sees its failed result and the fresh observation. A failed recovery is logged
   and the turn goes on. Idle: `IdleTracker` is fed by buyer speech start and chat; `watch_session` speaks the
   prompt and ends with `idle` (task 1.5, unchanged). Abuse: the model is the classifier (it calls
   `end_session(abuse)`, or `end_session(off_topic)` after repeated off-topic attempts per the system prompt);
   `Conversation` applies `AbuseTracker`: the first time the end is cancelled and the localised `abuse_warning`
   line is spoken, the next time the session ends with `abuse` after the closing line. No event type exists for
   the warning (contracts unchanged), so it is logged (`abuse.warned`).
10. **Copied from main** (identical files, clean merge): `telemetry/metrics.py`, `knowledge/rag_client.py`,
    `session/costs.py`, `session/recovery.py`, `config/prices.yaml` and their tests, to use the metric, RAG and cost
    APIs. Main's `configure_metrics` wiring in `main.py`/`lifecycle.py` is left to the merge.

## How the wiring is tested (all with fakes, `tests/unit/`)
| Piece | Test |
| --- | --- |
| LLM first-token timeout -> fallback model | `test_live_agent.py::test_first_token_timeout_falls_back_to_the_next_model` |
| Circuit breaker gauge | `test_telemetry_metrics.py`, `test_session_recovery.py` |
| Voice start reconnect / text-only | `test_voice_that_never_starts_leaves_a_text_session` |
| TTS down -> captions only + notice | `test_tts_failure_sends_captions_and_notifies_once` |
| Silent re-login + retry once | `test_login_expired_mid_session_relogs_in_and_retries_once` |
| Browser crash reload | `test_browser_watch.py`, `test_browser_crash_is_recovered_before_the_next_action_with_the_reload_line`, `test_failed_browser_recovery_does_not_break_the_turn` |
| Abuse warning then end | `test_abuse_gets_one_warning_then_ends_the_session_as_abuse` |
| Idle prompt / end | `test_lifecycle.py` (watch_session) |
| turn.latency, spans, metrics, usage | `test_voice_turn_emits_turn_latency_metrics_spans_and_usage`, `test_live_parts.py` |

## Merge note
The provider factories in `session/live_factory.py` only add the local engines (Vosk/Piper, Ollama); a parallel
branch adds Sarvam adapters. Keep both sides' registry entries when merging.

## Consequences
- In-room behaviour (real WebRTC audio, barge-in timing, widget captions/chat) is unverified here (firewall);
  all wiring is tested with fakes. Browser-crash recovery is tested with a fake runtime, not a real Chromium
  crash.
- Local STT cannot detect language on its own (Vosk); switching relies on the picker or Devanagari chat text.
