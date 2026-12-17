# 0035: Meeting briefs (task 2.6)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16
- Context: prompts/phase-2-meetings.md task 2.6 ("Brief includes participants (name, talk time, questions asked by
  each), plus standard fields") and the phase 2 exit criterion "Waiting-room timeout and removal handled cleanly with a
  brief still produced"; ADR 0019 (post-processing and briefs), ADR 0024 (meetings schema and service)

## Decisions
1. **Participants live in `buyer.participants`** (already in brief.json). The contract is extended additively: each
   participant gains `email_masked`, `is_host` and `turns`; the brief gains an optional top-level `meeting` object
   (`platform`, `outcome`, `admitted`, `in_call_s`), `outcome` one of `completed`, `waiting_room_timeout`,
   `removed_by_host`, `not_admitted`, `bot_failed`. Both are **code-owned**: they are removed from the model's view
   of the schema (like `links`), so the model can neither invent nor alter talk times or attributions. Widget and link
   briefs get neither field and are otherwise unchanged.
2. **Prompt versions.** `brief/v1.md` stays as is for widget and link sessions (`prompt_version = brief@v1`). Meeting
   sessions use `brief/v2.md` (`brief@v2`, documented in 05-prompts.md section 4.1): v1's rules plus multi-speaker
   guidance (host = usually the seller's rep, `buyer` = the prospect side), the meeting facts and a participants list
   (names, host flag, talk time, turns; no emails), and "if no demo took place, say so". Keeping v1 avoids changing
   already-evaluated widget behaviour; one prompt per channel family is simpler than conditionals in one template.
3. **Inputs.** For channel `meeting`, PostProcessing reads (same tenant transaction, RLS) the session's latest
   `meetings.meeting_bots` row (`platform`, `bot_name`, `status`, `leave_reason`, `admitted_at`, `left_at`) and its
   `meetings.participants` rows, plus the final human utterances (transcript.json or `utterance.final` events).
   `utterance.final` payloads (and transcript.json turns) may carry two new optional keys from the worker:
   `participant_id` (the provider's participant id = `participants.provider_participant_id`) and `duration_ms`.
4. **Attribution.** An utterance belongs to the participant row with the same `provider_participant_id`; else to the row
   whose `display_name` equals the speaker label (case and spacing ignored, and only when the ids do not contradict);
   else to a participant built from the label ("Participant" when there is none). A row named like the bot that never
   spoke is the bot itself and is dropped. At most 50 participants, ordered by talk time.
5. **Talk time.** `participants.talk_time_s` when above 0 (provider-measured, written by the meeting transport); else
   the sum of `duration_ms` of the participant's utterances; else an estimate of 2.5 words per second (150 wpm) over
   the utterance text. Whole seconds.
6. **Question heuristic** (`Meetings/QuestionDetector.cs`). Each utterance is split into sentences. A sentence is a
   question when it ends with `?`, `？` or `؟`; or when it has no end punctuation (STT often adds none) and its first
   word - after an optional address to the agent ("Ava, ...") and fillers ("so", "and", "okay", "um", ...) - is an
   English interrogative or auxiliary (what, how, why, when, where, who, which, can, could, do, does, did, is, are,
   will, would, should, any, ...). A sentence ending in `.` or `!` is not a question (STT decided). Questions need at
   least two words; tag questions ("right?", "you know?", "can you hear me?") are dropped. Verbatim, masked, at most
   300 characters, unique per participant, at most 10 per participant. Non-English interrogatives without `?` are not
   detected (known limitation).
7. **Personal data.** Names are shown (allowed by hard rule 12); participant emails only as `email_masked`
   (`j***@acme.com`); every participant string is also passed through `PiiMask.Text`. Emails are never put into the
   prompt. Logs carry ids, counts and outcome codes only.
8. **Meeting outcome** (`Meetings/MeetingOutcomes.cs`) from the bot row: leave reason `waiting_room_timeout` (ours) or
   `timeout_exceeded_waiting_room` (Recall `sub_code`) = `waiting_room_timeout`; `bot_kicked_from_call`,
   `bot_kicked_from_waiting_room`, `removed_by_host`, `removed_from_meeting`, or session end reason
   `removed_from_meeting` = `removed_by_host`; status `failed` = `bot_failed`; never admitted = `not_admitted`; else
   `completed`. The Recall sub-codes are taken from its public docs and are not verified live.
9. **A brief even when no worker ran.** A bot that ends before a worker took its session (waiting-room timeout,
   removal from the lobby, provider failure) never yields a `SessionCompleted`: Meetings only closes the session
   (`failed`, ADR 0024). PostProcessing therefore also consumes `MeetingBotStateChanged` on its own queue
   `meeting.state.postprocessing` (bound to `meeting.state`, dead-letters to `demo.dead`). On `left`/`failed` it waits
   `BRIEF_SETTLE_SECONDS`, loads the session under the message's tenant, and only when the session is `failed` with no
   `worker_id` runs the normal pipeline (store, deliver, `BriefReady`) with a synthesised completion (end reason from
   the outcome, zero usage). A session a worker ran gets its brief from the worker's own `SessionCompleted`, whose
   brief also carries the outcome (e.g. removed by host while in the call). Bots cancelled before joining
   (`leave_reason = cancelled`) get no brief. The pipeline's one-brief-per-session rule makes redelivery safe.
10. **Tenant on `MeetingBotStateChanged`.** The message gains an optional `tenant_id` (additive), set by Meetings from
    the bot row, so PostProcessing works under RLS with the app role instead of the ops role (hard rule 7, as ADR 0019
    trusts `SessionCompleted`). A message without it is ignored.
11. **Fallback brief.** With no participant speech (always the case for a lobby timeout) or no valid model answer, the
    facts-only brief states what happened ("The agent waited in the Zoom meeting's waiting room and was not admitted
    before the timeout; no demo took place.") and lists the participants' detected questions; the score is the
    formula's (cold when nobody spoke).
12. **Rendering.** Email (HTML and text) and Slack show a meeting line (platform and outcome) and a Participants section:
    `Name (host) - 3 min 20 s talk time, 5 turns, masked email` with each participant's questions. All values HTML- or
    Slack-escaped as before.

## Consequences
- Talk time and attribution are only as good as what the worker/transport records; until task 2.3 writes
  `participants` rows and `participant_id`/`duration_ms`, briefs fall back to name matching and word-count estimates.
- A lost `MeetingBotStateChanged` (Meetings logs but does not retry a failed publish, ADR 0024) means no brief for a
  bot that never got a worker; an outbox or a sweep would close that gap.
- The worker must keep sending `actor = participant` with `speaker_name` for meeting speech.
