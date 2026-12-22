# 0022: Observability: dashboards, alerts, metric sources and cost accounting (task 1.13)

Status: accepted
Date: 2026-12-16

## Context
07-infra-config.md section 4 asks for Grafana dashboards 1-4 and seven Prometheus alerts; 04-worker.md section 11
names worker histograms and counters; task 1.13 also asks for cost accounting from `config/prices.yaml`. The stack
is OpenTelemetry -> collector -> Prometheus (remote write) -> Grafana (ADR 0007). There was no metrics catalogue.

## Decisions
1. **Metrics catalogue** `infra/prometheus/metrics.yaml`: name, type, unit, labels, emitter, status
   (`emitted` / `to_wire`). A worker unit test (`tests/unit/test_observability_infra.py`) parses every dashboard
   query and alert expression with `promql-parser` (0.12.0, dev dependency), requires every metric and label it uses
   to be catalogued, checks dashboard/rule structure and the spec's alert windows and severities, and checks that
   every `emitted` metric is created by its emitter's code. `promtool` is not installable through a package manager
   here, so it is not used (see "Needs a human").
2. **Names are series names.** The collector exports with `translation_strategy: UnderscoreEscapingWithoutSuffixes`,
   so `assign_wait_ms` stays `assign_wait_ms_bucket` (not `assign_wait_ms_milliseconds_bucket`) and counters keep
   the `_total` they are created with. Region is a metric label (`ready_workers{region}`), not a resource attribute.
3. **Session-level metrics come from Core.Api, not from the worker.** A worker serves one session and exits
   (hard rule 6). A counter a short-lived process exports for the first time is a new series whose first value
   Prometheus cannot see as an increase, so `increase()`/`rate()` would lose most of a worker's sessions, errors and
   cost (Remote Write 2.0 created timestamps are not ready in the collector). Core.Api already consumes every
   session event (`session.events`) and is long-lived, so `SessionEventMetrics` derives: `voice_turn_latency_ms`
   and `voice_turn_stage_ms` (stages `stt`, `llm`, `tts` from `turn.latency`), `session_start_ms`
   (`session.started` latency_ms), `tool_calls_total`, `tool_duration_ms`, `tool_errors_total`,
   `guardrail_blocks_total`, `playbook_runs_total`, `session_errors_total{code,app_id}` (drives `LoginFailures`),
   and from `session.ended`: `sessions_total`, `session_minutes_total`, `session_cost_usd_total{tenant,component}`,
   `llm_tokens_total{model,direction}`. A redelivered batch whose events were partly stored already is not counted
   (counted only when every accepted event was newly inserted). Label values from worker payloads are bounded
   (charset `[A-Za-z0-9_.:/-]`, 64 chars, else `other`; at most 16 models per session); numbers are clamped.
   The Orchestrator adds `worker_cpu_pct` / `worker_mem_mb` histograms from heartbeats (region from its own options).
4. **The worker exports only per-call measurements** (`telemetry/metrics.py`): `llm_first_token_ms` (recorded in
   `LlmGuard.stream`), `tts_first_audio_ms`, `observation_build_ms` (instruments ready, callers to wire) and the
   `provider_circuit_open` gauge (set by `CircuitBreaker`). OTLP gRPC export only when `OTEL_EXPORTER_OTLP_ENDPOINT`
   is set (and `OTEL_SDK_DISABLED` is not true), standard `OTEL_*` configuration, `OTEL_METRIC_EXPORT_INTERVAL=5000`
   by default, flushed on exit. Known gap: histogram samples recorded before a worker's first export are not visible
   to `rate()` (same reason as 3); with a 5 s interval that is at most the first turn of a session.
5. **`session.ended` payload** (additive; the 01-contracts table does not list this event's keys):
   `{end_reason, duration_s, cost_usd: {llm, stt, tts, meeting}, cost_complete, llm_tokens: {model: {input, output}}}`.
   The fail path (`worker_error` before live) now also records `session.ended`, so `sessions_total` counts every
   session that reports. Sessions whose worker died without reporting are not counted (the Orchestrator's sweeper
   fails them; a metric for that is left for later). `session.started` carries `latency_ms` = assignment to live.
6. **Cost accounting.** `prices.yaml` gains optional `stt` (USD per audio minute), `tts` (USD per million chars)
   per provider and `meeting.per_minute`; local engines are priced 0. `UsageMeter.breakdown()` prices each component;
   units without a price, or STT/TTS usage not attributed to a provider, make the figure incomplete (logged, as
   before). `SessionCompleted.cost_usd` = sum of the components; the Orchestrator persists it to
   `core.sessions.cost_usd` (clamped, already in place since task 1.4; now asserted by an integration test).
7. **Bucket boundaries** shared: `MetricBuckets` (C#) / `MS_BUCKETS` (Python), fine around 1.2-1.5 s.
8. **Alerts** follow the table literally. `ProviderCircuitOpen` uses `max_over_time(...[1m])` because the breaker
   re-closes after its 30 s cooldown. `LoginFailures` carries `notify_tenant_admins: "true"` for the notification
   route (Integrations, later). `BriefDelay` and `MeetingJoinFailures` use `brief_delay_ms` and
   `meeting_joins_total`, catalogued as `to_wire` (owned by PostProcessing and Meetings).

## Assumptions
- Turn breakdown "eos, stt, llm, tts": the `turn.latency` payload has three segments, recorded as stages `stt`
  (end of speech to final transcript, which includes end-of-speech detection), `llm`, `tts`.
- "Cost per session minute by component" = component cost / all session minutes in the window.
- Dashboard 5 (meetings) is out of scope for task 1.13 (Phase 2).
- OpenTelemetry Python packages pinned to 1.45.3, the version already locked through livekit-agents (latest is
  1.46.1) to avoid moving livekit's transitive dependencies.

## Consequences
- Dashboards and alerts work without worker changes for everything derived from events; new event payload keys
  reach Prometheus by extending `SessionEventMetrics`.
- Instruments still to call (exact names): `tts_first_audio_ms` (`WorkerMetrics.tts_first_audio`, voice/),
  `observation_build_ms` (`WorkerMetrics.observation_build`, browser/observation.py), `llm_first_token_ms` for agent
  loop calls that bypass `LlmGuard.stream`, `UsageMeter.llm/stt/tts` from the agent loop and voice pipeline,
  `brief_delay_ms` (PostProcessing), `meeting_joins_total{outcome}` (Meetings); `turn.latency`, `tool.result`
  (with `latency_ms`) and `playbook.finished` events from the agent loop.
