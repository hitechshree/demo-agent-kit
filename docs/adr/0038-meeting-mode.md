# 0038: Worker meeting mode (task 2.3)

- Status: accepted for the fake path (autonomous build; awaiting human review)
- Date: 2026-12-16
- Context: prompts/phase-2-meetings.md task 2.3; 04-worker.md section 12; 05-prompts.md section 3; 01-contracts.md
  (meeting tools, `MeetingCommand`, `utterance.final`); ADR 0004 (task 0.8 spike, productionised here), ADR 0024
  (meetings service), ADR 0025 (stage topics), ADR 0035 (participants for briefs)

## Decisions
1. **Module layout** (`apps/worker/demo_agent/meeting/`): `events.py` (provider-neutral events: utterance with
   `duration_ms`/`language`, chat, bot state, participant join/leave, screenshare on/off, audio frame),
   `transport_ws.py` (`MeetingTransport` protocol + the real websocket client), `fake_transport.py` (scripted fake +
   `VirtualClock`, re-exported from `transport_ws` for old imports), `echo.py`, `addressed.py` (unchanged rules 1-4,
   classifier 300 ms), `commands.py` + `lines.py` + `lines/{en,hi}.yaml`, `disclosure.py`, `participants.py`,
   `questions.py`, `stage.py`, `chat.py`, `readability.py`, `mode.py`. Meeting tools are in `tools/` (one module each).
   Nothing in `session/` or `voice/` was changed (task 1.7 owns them); wiring is listed under Consequences.
2. **Transport protocol (assumption).** The worker is a websocket *client* of `AssignSession.meeting.transport_ws_url`,
   authenticated with the worker JWT (`Authorization: Bearer`). Inbound JSON messages are Recall.ai real-time event
   shapes (`{"event", "data": {"data": {...}}}`; `transcript.data` with words and relative timestamps,
   `participant_events.join|leave|chat_message|screenshare_on|screenshare_off`, `audio_mixed_raw.data`,
   `audio_separate_raw.data` with base64 PCM), plus `bot.state` / `bot.status_change` (Recall status codes or the
   contract's `MeetingBotState` values). Outbound: `{"action": "send_chat"|"stop_recording"|"switch_output"|"leave"}`.
   Recall itself pushes to a URL and takes chat/leave as REST calls with our API key, which the worker must not hold,
   so a relay in `DemoAgent.Meetings` must terminate Recall's socket and expose this protocol. **The relay is not
   built** (no key, no way to verify Recall's live payloads). Unknown or malformed messages are ignored, never raised.
3. **Reconnect**: backoff 0.2, 0.5, 1, 2 s (04-worker.md section 14), counter reset on each successful connect,
   `TransportLostError` after 10 consecutive failures (meeting ends `worker_error`). Actions sent while disconnected
   are queued (max 100) and flushed after reconnect. `leave` stays pending until the provider confirms with a terminal
   bot state (`left`, `failed`), or is silent for 5 s, or the socket closes after a second `leave` (one re-send after a
   reconnect, because a leave written into a socket the peer was closing is lost silently). Meeting mode drains, but
   ignores, events after it has left. The URL and token are never logged.
4. **Echo guard (12.1)**: own-id audio, transcripts and chat are dropped; utterances under the persona's name are
   dropped (mixed-audio echo); mixed audio is gated while the agent speaks plus a 250 ms tail. `WsMeetingTransport.speak`
   runs an injected `Speaker` (TTS into the LiveKit room) inside the gate. Per-participant audio of humans always passes
   so barge-in detection keeps working. Allowed frames go to an optional `audio_sink` (the STT path, task 1.7).
5. **Commands** come from `lines/<lang>.yaml`. Every language file is matched on every utterance (people switch
   language; STT writes Hindi in Devanagari or Latin script, so both are listed); replies use the persona language
   with English fallback. Tokens now keep Indic vowel signs and viramas (Python's `\w` splits "रुकिए") and are NFC
   normalised. Hindi replies avoid gendered first-person verbs. Control-plane `MeetingCommand` messages go through
   `MeetingMode.handle_command_message`; `leave` by API ends as `admin_ended`, by voice/chat as `buyer_done`.
6. **Disclosure** once per meeting: chat on `in_call` (persona `disclosure_text[lang]` when set, else the localised
   default), spoken after the first rep utterance or 10 s. The 10 s check now runs in `check_timers` (after each
   event and on a 1 s real-time tick), not an `asyncio.sleep` task, so virtual-clock replays exercise it too.
7. **Participants (item 7, ADR 0035).** `ParticipantTracker` keeps presence, host flag, email, turns and talk time
   (provider `duration_ms`, else 400 ms per word). A rep = host or an email in the tenant's rep list. Because the worker
   has no database access, rows are written by a new internal endpoint **`PUT /internal/v1/worker/meeting/participants`**
   in Core.Api (worker JWT; session and tenant from the token only, hard rule 7; meeting sessions in an active status;
   max 200 rows; raw parameterised upsert under RLS on `(session_id, provider_participant_id)`; talk time only grows,
   `first_seen_at` only moves earlier, host flag is sticky, email kept when a later report has none). Debounced to
   one write per 5 s while something changed, plus a final flush. Meeting `utterance.final` events carry
   `participant_id`, `speaker_name` and `duration_ms` (`confidence` is null: providers send none).
8. **Question queue**: while the agent answers, a different person's addressed question waits (one per person, max 3,
   newest per person wins); when the answer ends the next is taken with "<name>, to your question." The same person
   asking again still replaces their own question (ADR 0004). Pause, leave and screenshare clear or hold the queue.
9. **Screenshare**: when a participant starts sharing, the answer in progress is cancelled and re-queued first, the
   agent says once "I'll wait while you share your screen.", and addressed questions are queued; commands still apply.
   When that participant stops sharing (or leaves) the queue resumes.
10. **Caps**: 60 minutes after `in_call` -> time-limit line, leave, `max_duration`. When every human has left (after at
    least one was seen) for 30 s -> leave without a goodbye, `meeting_ended`. A bot `left` state we did not cause ends
    as `removed_from_meeting` when humans were present, else `meeting_ended`; `failed` -> `worker_error`.
11. **Meeting tools** act on `ToolContext.meeting` (`MeetingControls`, implemented by `MeetingMode`): without it they
    return `NOT_AVAILABLE_IN_CHANNEL`. `send_meeting_chat` strips markdown (links become `text (url)`) and runs every
    sentence through the turn's `SpeechFilter.claim_violation` (new public method): unsupported claims become the
    will-confirm line and an `open_question` event (hard rules 8 and 9 apply to chat too). `set_presence` and slides
    publish the stage messages of ADR 0025. `switch_output` is a transport action. `leave_meeting` says the goodbye
    line (or the closing line) and leaves, ending `buyer_done`.
12. **`present_slides` is not implemented here**: task 2.4 (branch `phase2/task-2.4-slides`, ADR 0032) provides
    `tools/present_slides.PresentSlides` and `meeting/slides.py`. This branch adds no `tools/present_slides.py` (no merge
    conflict) and leaves a marked HOOK in `tools/dispatcher.py` next to `HANDLERS`: register `PresentSlides(presenter)`
    for meeting sessions (or wrap the loop's executor with `route_present_slides`). Until then the dispatcher answers
    `NOT_AVAILABLE_IN_CHANNEL`. 2.4 publishes its own `slide` stage messages; `meeting/stage.py` keeps only `persona`
    and `presence` senders in use.
13. **Readability (12.6)**: `meeting/readability.py` (zoom max(app, 125) %, cursor x1.3, 20 px labels, 400 ms after a
    page change). `ActionExecutor` gained keyword-only `cursor_scale`, `highlight_font_px`, `after_change_ms`
    (defaults unchanged) and `overlay.js` an optional label font size. Zoom is CSS `zoom` on the root element via an
    init script (`apply_zoom`), relying on Chromium's standardized zoom keeping hit-testing and boxes consistent.

## Consequences
- **Not wired yet** (left for the integration after task 1.7 merges, to avoid conflicts in `session/`): creating
  `MeetingMode` from `AssignSession.meeting` in `Worker._live`, passing `MeetingMode.speak` as the agent loop's
  `speak`, `agent_responder(loop.handle_turn)` as the responder, a `ToolContext(meeting=mode)`, the RabbitMQ
  consumer for `meeting.command.<session_id>`, the `audio_sink` into STT, the stage publisher on the LiveKit room,
  `apply_zoom` + readability options at browser start, and `meeting_minutes` in usage.
- Not verified live: Recall payloads, the relay, the real echo path, zoom with real target apps, Hindi STT spellings.
- Pre-existing build break on main fixed: a duplicate `using` in `Core.Api/CoreApiSetup.cs` (CS0105 with
  warnings as errors) from an earlier merge.
- The replay harness (`spikes/meeting_sim.py`) now has 23 cases (two Hindi commands added).
