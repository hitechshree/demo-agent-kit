# Runbook: meeting bots

**Alerts** (infra/prometheus/alerts.yml; dashboard 5 `demoagent-meetings`, infra/grafana/dashboards/05-meetings.json):

| Alert | Condition | Severity | Status page |
| --- | --- | --- | --- |
| `MeetingJoinFailures` | > 20% of provider join requests failed in 30 min (`meeting_joins_total{outcome="failed"}`) | warn | meeting-bot, partial_outage |
| `MeetingBotsFailing` | > 20% of bots that started joining ended `failed` (provider `bot.fatal`) in 30 min | warn | meeting-bot, partial_outage |
| `MeetingVoiceLatencyHigh` | meeting voice turn p50 > 1.8 s for 10 min | warn | meeting-bot, degraded_performance |
| `MeetingWaitingRoomTimeouts` | > half of the bots that reached a lobby timed out in 1 h (and at least 3) | warn | none |

All route to `oncall-warn` (Slack); the first three also to the status page webhook (ADR 0029).

## How a meeting bot works today
1. `POST /v1/meetings/bots` (admin console, Slack `/demo-agent join`, calendar auto-join, widget) creates the bot and its
   meeting session (ADR 0024, 0034). Meetings asks the provider (`RecallMeetingTransport`; `FakeMeetingTransport`
   without `RECALL_API_KEY`) to join; a refusal or HTTP error is `meeting_joins_total{outcome="failed"}` and the bot
   becomes `failed` (`leave_reason = provider_error`).
2. Provider webhooks (`POST /v1/hooks/meeting-provider`, signed) move the bot `joining -> waiting_room -> in_call ->
   left | failed`. Every state entered is `meeting_bot_states_total{state,platform}`; admission time is
   `meeting_time_to_admit_ms`.
3. A bot still in the lobby after `WAITING_ROOM_TIMEOUT_MIN` (10) leaves, the requester is notified (logging notifier
   until Integrations notifications are wired) and `meeting_waiting_room_timeouts_total` counts it.
4. Every ended bot publishes `MeetingBotStateChanged`; for a bot no worker ever ran (lobby timeout, removal from the
   lobby, provider failure) PostProcessing still writes a facts-only brief (ADR 0035).
5. In the call the worker runs meeting mode (ADR 0038). Core.Api derives `meeting_addressed_checks_total`,
   `meeting_addressed_confidence` and `meeting_commands_total` from its session events.
6. Not built yet (BLOCKERS B-015): the relay between Recall's real-time socket and the worker. Until it exists no
   meeting reaches the worker in production, so the voice and addressed panels stay empty.

## Triage
- **Join failures / bots failing**: Meetings logs `Meeting bot <id>: provider error <ExceptionType>` (HTTP status
  only, never the URL). Check the provider's status page and our `RECALL_API_KEY` / `RECALL_REGION`; a 401/403 is the
  key, 429 is the provider's rate limit, 5xx is the provider. `leave_reason` of failed bots (admin console Meetings
  page or `GET /v1/meetings/bots/{id}`) holds the provider's `sub_code` when it sent one.
- **Lobby timeouts**: dashboard panel "Waiting-room timeouts" by platform. One tenant or one platform? Hosts must
  admit the bot (Zoom: waiting room; Teams: lobby; Meet: "admit"). Tell the tenant to allow the agent's address or
  turn the lobby off for invited guests; a timeout is not an outage.
- **Voice latency**: same steps as `docs/runbooks/provider-outage.md` (LLM/STT/TTS provider latency, circuit breakers),
  filtered to channel `meeting`.
- **Addressed rate drops to zero or jumps to 100%**: compare the rule split (wake/handover/follow_up). A jump in
  `follow_up` with low confidence points at the fast classifier model (`LLM_FAST_MODEL`, `ADDRESSED_CONFIDENCE_MIN`).

## Checks before closing
- New bots reach `in_call` (dashboard 5 "Bots entering each state").
- Briefs for ended meetings exist (`core.briefs` row per meeting session, or the session page in the admin console).
- Real-meeting checks (needs Recall keys and the relay; HUMAN-TODO): `cd apps/worker && LIVE_TESTS=1 uv run pytest -m
  live tests/live/test_meetings_live.py`.
