# Runbook: provider outage (LLM, STT/TTS, LiveKit, Recall.ai, CRM, email/Slack)

**Alerts that point here:** `VoiceLatencyHigh` (page), `NoWarmWorkers` (page), `ToolErrorSpike`,
`ProviderCircuitOpen`, `BriefDelay`, `MeetingJoinFailures` (warn). Customer-visible ones also set the status page
component through the `statuspage` receiver ([alert-routing.md](alert-routing.md)).

## First 10 minutes (any provider)
1. Acknowledge the page. Open Grafana: "Voice latency" (p50/p90 by stage `stt`, `llm`, `tts`), "Agent reliability"
   (sessions by `end_reason`, tool errors by code), "Capacity" (ready workers, assign wait), "Cost" (tokens by model).
2. Identify the provider from the stage that moved: `voice_turn_stage_ms{stage="llm"}` -> LLM; `stt` -> STT (includes
   end-of-speech detection); `tts` -> TTS; `session_start_ms` / `MEDIA_FAILED` errors -> LiveKit.
3. Check the vendor's own status page. If it confirms an incident, link it in the incident channel.
4. If buyers are affected for more than 10 minutes, the incident commander confirms or edits the status page
   component the alert set and posts a public incident note (the webhook only sets component status, ADR 0029).
5. Mitigate with the table for the provider, then verify (end of this page).

## What the code does today (read before mitigating)
- Workers read provider settings from env at start and serve one session each (hard rule 6). A configuration change
  reaches new sessions only after the worker containers are recreated:
  `docker compose -f infra/docker-compose.yml --env-file .env up -d worker` (compose), or
  `kubectl rollout restart` of the worker deployment (Helm, not built yet: task 3.6). Recreating stops live sessions
  after a 10 s grace (`sigterm_grace_s`); if the provider is down they are failing anyway.
- `session/recovery.py` has the 04-worker.md section 14 recovery pieces: `LlmGuard` (4 s first-token timeout, one
  retry on the next model in `LLM_FALLBACK_MODELS`), `CircuitBreaker` (5 failures in 30 s opens a provider for 30 s,
  sets `provider_circuit_open`), `reconnect` (STT/TTS backoff 0.2/0.5/1/2 s) and `TtsHealth` (captions only after
  5 s of TTS down). **They are not wired into the live session on `main` yet**: the agent loop
  (`agent/loop.py`) and the voice LLM bridge (`voice/llm_bridge.py`) call the provider directly. Consequences until
  that wiring lands (not built yet: follow-up of tasks 1.6/1.7): no automatic model fallback, `ProviderCircuitOpen`
  and `llm_first_token_ms` stay silent, and an STT/TTS failure ends the turn instead of degrading to captions.
  Mitigation is manual, as below.
- LLM adapters that exist: `ollama/` (keyless, `OLLAMA_BASE_URL`), `openai-compat/` (an OpenAI-compatible server at
  the Ollama URL) and `openai/` (`OPENAI_API_KEY`). Google, Anthropic and Azure OpenAI adapters are not built yet
  (ADR 0005). STT engines: `faster_whisper`, `vosk`, `fake`; TTS: `piper`, `kokoro`, `fake`; no vendor STT/TTS adapter
  exists yet (ADR 0002), so `STT_API_KEY`/`TTS_API_KEY` are unused on `main`.

## LLM (live sessions)
**Symptoms:** `VoiceLatencyHigh`; `voice_turn_stage_ms{stage="llm"}` up; turns without answers; `ToolErrorSpike`
(the model misbehaves under load); vendor 429/5xx in worker logs (`service=worker`).
**Mitigate:**
1. Point the tiers at a working model, e.g. `LLM_FAST_MODEL`, `LLM_STRONG_MODEL`, `LLM_CLASSIFIER_MODEL` to a second
   `openai/` model, or to `ollama/qwen3:4b-instruct` (local, much slower: ADR 0005 / docs/spikes/models.md), and
   recreate the workers. Keep `LLM_FALLBACK_MODELS` set to the other provider so the breaker works once wired.
2. 429 (rate limit, not an outage): lower concurrency instead, `PLAN_CONCURRENT_SESSIONS` or `WARM_POOL_SIZE`, and
   ask the vendor for a quota increase.
3. Cost guard: watch "Cost" (`session_cost_usd_total`, `llm_tokens_total`) after switching models.
**Back:** restore the env, recreate workers, compare `voice_turn_latency_ms` p50 with the week before.

## LLM (briefs, PostProcessing)
**Symptoms:** `BriefDelay`; briefs with `model = fallback` (`briefs_total{source="fallback"}` rises).
PostProcessing times out each call after `BRIEF_LLM_TIMEOUT_SECONDS` (60) and stores the rule-based fallback brief
(`BriefFallback`), so sales still get a brief. **Mitigate:** usually nothing; for a long outage set
`LLM_STRONG_MODEL` for the `postprocessing` service to another provider and recreate it. Fallback briefs are not
regenerated automatically.

## STT / TTS
**Symptoms:** `voice_turn_stage_ms{stage="stt"|"tts"}` up, buyers say the agent does not hear or speak; worker log
`media.reconnect_failed` once wiring lands. **Mitigate:** today the engines are local (`STT_PROVIDER=faster_whisper`,
`TTS_PROVIDER=piper` run inside the worker), so an "outage" is a worker problem: check CPU (`worker_cpu_pct`), the
model files (`VOICE_MODELS_DIR`, `python -m demo_agent.voice.models`) and the last worker image. When vendor adapters
exist, switch `STT_PROVIDER`/`TTS_PROVIDER` back to the local engines and recreate workers (quality and latency drop;
languages other than `en`/`hi` are not covered locally).

## LiveKit (media)
**Symptoms:** sessions fail with `MEDIA_FAILED` (worker could not join the room), `session_start_ms` up, visitors see
no video or audio; `NoWarmWorkers` if workers crash-loop. **Check:** `livekit` container/pods healthy
(`wget -qO- http://livekit:7880`), UDP 50000-50100 reachable from the internet, TCP 7881 fallback, `LIVEKIT_URL`
(workers) and `LIVEKIT_PUBLIC_URL` (browsers) correct, keys not rotated on one side only
([rotating-credentials.md](rotating-credentials.md)). LiveKit is self-hosted (ADR 0007); there is no second media
path, so restore the server (restart, roll back its config) and set the `live-demos` status component to
`major_outage` by hand if the alerts have not.

## Recall.ai (meeting bots)
The Meetings service and `RecallMeetingTransport` are not built yet (task 2.1); with `RECALL_API_KEY` empty the fake
transport is used, and `meeting_joins_total` (drives `MeetingJoinFailures`, status component `meeting-bot`) is not
emitted yet. Once built: check Recall's status page and the inbound webhook signature failures
(`RECALL_WEBHOOK_SECRET`); bots stuck in `joining`/`waiting_room` leave after `WAITING_ROOM_TIMEOUT_MIN` (10).
Tell sellers to send a share link (`POST /v1/links`) instead of inviting the bot until Recall recovers.

## CRM (HubSpot, Salesforce)
CRM push is not built yet (task 3.3). The schema already keeps `core.briefs.crm_sync_status`
(`pending`/`synced`/`failed`/`skipped`) and `crm_sync_detail`; task 3.3 adds retries and a delivery log. During a CRM
outage briefs keep being created and emailed; after recovery, re-push the `failed` ones (task 3.3 tooling).

## Email (SMTP) and Slack brief delivery
`BriefDelivery` sends one email to all recipients over `SMTP_URL` (30 s timeout) and posts to each Slack webhook
(10 s); failures are counted in `DeliveryOutcome` and logged, the brief stays stored and visible in the console.
**Mitigate:** fix or switch `SMTP_URL` and recreate `postprocessing`; tell the tenant to read briefs in the console
meanwhile. Failed deliveries are not re-sent automatically.

## Verify recovery
- Alerts resolved; status page component back to `operational` (the webhook sends the resolve; check the page).
- Two demos end to end (widget and link): `session.started`, answers within the p50 target, `session.ended` with
  `end_reason` not `worker_error`.
- `voice_turn_latency_ms` p50 under 1.5 s for 30 minutes; no `MEDIA_FAILED`/`START_FAILED` errors.
- Write the incident note: start/end, provider, sessions affected
  (`sum(increase(sessions_total{end_reason="worker_error"}[<window>]))`), what we changed, what we changed back.
