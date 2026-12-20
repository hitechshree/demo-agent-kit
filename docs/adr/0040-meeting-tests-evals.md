# 0040: Meeting tests, evals, dashboard 5 and meeting alerts (task 2.7)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-21
- Context: prompts/phase-2-meetings.md task 2.7; docs/build/08-testing-evals.md section 5.2; ADRs 0022
  (observability), 0024 (Meetings service), 0029 (alert routing), 0035 (meeting briefs), 0038 (meeting mode);
  hard rules 10, 11, 12; BLOCKERS B-015 (no Recall -> worker relay).

## Decisions
1. **Ten fake-transport scenarios: reuse, then fill gaps.** Coverage before this task and what was added:
   | Scenario | Already covered | Added |
   | --- | --- | --- |
   | lobby timeout | C# state machine + sweep + notify; facts-only brief (unit and PostProcessing store test) | worker: lobby leave ends `meeting_ended`, nothing posted or spoken; C#: webhook -> sweep -> `MeetingBotStateChanged` -> real PostProcessing handler -> one stored brief (`waiting_room_timeout`), redelivery idempotent, timeout metric |
   | admit | C# transitions | worker: disclosure chat posted once, only after admission (re-sent `in_call` ignored); C#: admit time metric with `lobby=true` |
   | removed by host | C# `bot_kicked_from_call` transition; brief after worker completion | worker: removal mid-answer cancels speech, end `removed_from_meeting`; C#: removal **from the lobby** (`bot_kicked_from_waiting_room`) and in call, both to a stored `removed_by_host` brief |
   | two speakers at once | meeting_sim 23-case replay, queue unit test | eval scenario `meeting-two-questions-at-once` (real time) |
   | wake word / rep handover | addressed-rule unit tests | eval scenarios (alias wake word, handover) |
   | pause/resume, stop recording | unit tests per command | worker: every command x every source (voice, chat, api) applied within 1 s real time during a 2 s answer; stop recording before the spoken disclosure |
   | participant screenshare | mode unit test | eval scenario (real time) |
   | network drop + rejoin | ws reconnect unit tests | worker: disclosure posted once across two connections, speech resumes, buyer_done; C#: provider re-sending `joining_call` while in call does not move the bot or republish, commands still work |
2. **Bug fixed by the scenarios.** `MeetingMode._on_state` ended a lobby leave with `removed_from_meeting` when the
   lobby audio had produced a participant. Now `removed_from_meeting` needs `joined_at` (admitted); otherwise
   `meeting_ended`.
3. **Meeting evals run meeting mode, not the browser.** `Scenario.channel: meeting` with a `meeting:` block (persona,
   scripted replies, steps: state/join/left/say/chat/screenshare/api, expectations). The runner drives the real
   `MeetingMode` over `FakeMeetingTransport` (VirtualClock unless a scenario needs real time) and scores disclosure
   first-and-once, step outcomes, end reason, spoken sequence, recording stopped, commands applied and within
   1000 ms. Eleven scenarios in `evals/scenarios/meetings.yaml` (5.2's ten + lobby timeout), suites `meetings` and
   `nightly`; three in `smoke`. New gate `meetings_100` (every meeting scenario passes). With live providers the
   follow-up classifier is the real `LlmAddressedClassifier`; with `PROVIDERS=fake` a scripted classifier.
4. **`rule` in `meeting.addressed_check`.** Additive payload field (wake, handover, follow_up, chat, none) so
   dashboard 5 can split the addressed rate by rule. No schema change: the event payload is an open object.
5. **Metrics.** Meetings service meter `DemoAgent.Meetings` (`MeetingsMetrics`): `meeting_joins_total{outcome}`
   (was catalogued `to_wire`), `meeting_bot_states_total{state,platform}`, `meeting_time_to_admit_ms{platform,lobby}`,
   `meeting_waiting_room_timeouts_total{platform}`. Platform is bounded to zoom/teams/meet/other; no URL or id
   labels (hard rule 12). Core.Api derives `meeting_addressed_checks_total{addressed,rule}`,
   `meeting_addressed_confidence{rule}` and `meeting_commands_total{command,by}` from session events (labels
   outside the vocabulary become `other`/`unknown`), like the other session metrics (ADR 0022).
6. **Dashboard 5 and alerts.** `infra/grafana/dashboards/05-meetings.json` (uid `demoagent-meetings`). Alerts in a new
   group `demoagent-meetings`: `MeetingBotsFailing`, `MeetingVoiceLatencyHigh` (p50 > 1.8 s for 10 min, the phase
   2 target), `MeetingWaitingRoomTimeouts` (not customer-visible: no status labels). All meeting alerts, including
   the existing `MeetingJoinFailures`, point at the new `docs/runbooks/meetings.md`. Validation is the repo's
   existing checks (promql-parser + catalogue in `test_observability_infra.py`, routing in `test_alerting_infra.py`);
   promtool/amtool are not installed locally.
7. **Live tests.** `apps/worker/tests/live/test_meetings_live.py`: lobby on (admit, remove), lobby off (pause,
   resume, leave), optional lobby timeout (`LIVE_MEETINGS_SLOW=1`) and two speakers (`LIVE_MEETINGS_RELAY=1`,
   needs B-015), per platform. They drive a running stack through the public API with operator prompts and are
   skipped unless `LIVE_TESTS=1` and the variables are set. Never run in this build. Procedure and the real-meeting
   exit criteria: `docs/runbooks/meetings-live-tests.md`.

## Measured (fake transport, `PROVIDERS=fake`)
- Disclosure posted first and exactly once: 10/10 scenarios that admit the bot (lobby timeout correctly posts none).
- Commands: 100% applied (pause, resume, stop recording, leave; voice, chat, api); decision time <= 0.4 ms in the
  eval set; < 1 s wall clock in the worker test with a 2 s answer in flight.
- Lobby timeout and removal (from the lobby and in call): bot `left`, session `failed`, exactly one stored brief with
  outcome `waiting_room_timeout` / `removed_by_host`, no model call, no meeting URL in the brief.

## Not measurable here (SKIPPED-NEEDS-HUMAN)
30 real meetings, meeting voice turn p50 <= 1.8 s, interruption review (< 5%), 100% disclosure in real meetings:
see docs/runbooks/meetings-live-tests.md.
