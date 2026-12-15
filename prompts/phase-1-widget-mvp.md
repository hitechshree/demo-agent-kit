# Phase 1 prompt: widget MVP, single tenant (fresh Claude Code session, plan mode on)

```text
Read CLAUDE.md, docs/spec.md (User flows A and D; Component specs 1-8; Agent tools and prompts; Data model; Non-functional),
all docs/build/*.md files, and ADRs 0001-0005. Show me a plan, then implement task by task with the end-of-task summary.

PHASE 1 GOAL: one tenant (our own application as target app, plus the fixture app) gets a production-quality widget demo:
buyer clicks the widget -> live voice demo -> brief delivered by email/Slack in 2 minutes. 20 internal testers use it.

TASK 1.1 Database and migrations
 1. EF Core DbContext `DemoAgentDb` with every table in 02-database.md section 3 (core + knowledge; meetings tables in Phase 2).
 2. Tenant interceptor setting app.tenant_id per transaction; RLS policies via raw SQL in migrations.
 3. Partitioning job for session_events (monthly, 2 months ahead).
 4. `make migrate` and `make seed` (02-database.md section 5).
 5. Tests: RLS isolation test per table (generated test cases), migration up/down.

TASK 1.2 Core.Api
 1. Endpoints in 03-api.md sections 4.1, 4.2 (except explore), 4.3, 4.6 with auth per section 1, errors per section 3.
 2. OpenAPI generation + committed merged spec; CI drift check.
 3. Validation with FluentValidation for every request; problem details everywhere; ETags on map PUT.
 4. Integration tests for every endpoint: happy path, validation error, wrong role, other tenant -> 404.

TASK 1.3 Gateway
 1. YARP routes to services; JWT validation; widget key + Origin check; rate limits (03-api.md section 2) with Redis.
 2. Serve /stage and /d/<slug>/<token> pages. Tests for origin rejection and rate limiting.

TASK 1.4 Orchestrator
 1. Ready-set management in Redis, heartbeat expiry, AssignWorkerAsync with 3 s timeout, LiveKit token minting (visitor and agent),
    worker JWT minting.
 2. Recycling: on SessionCompleted or heartbeat loss, mark session completed/failed; compose restarts worker container
    (local: `restart: always`; k8s later).
 3. Metrics: ready_workers, assign_wait_ms.

TASK 1.5 Worker production lifecycle
 1. main.py + session/lifecycle.py implementing the state machine in 04-worker.md section 1 with timings enforced.
 2. Secrets via ISecretStore (file kind locally); sandbox reset (http_hook); storage-state cache in Redis (encrypted with
    a key from env WORKER_STATE_KEY).
 3. Event batching (every 2 s, max 200) to Core.Api; SessionCompleted with usage and artefact refs; recording upload to MinIO.
 4. Errors and recovery table (04-worker.md section 14) implemented with tests using fakes.

TASK 1.6 Agent brain
 1. prompts.py with Jinja2 templates from 05-prompts.md (demo_system v1, history_summary v1); prompt version logged.
 2. loop.py per 04-worker.md section 9 incl. streaming speech before tools, one tool at a time, max 8 steps, context budgets.
 3. routing.py (fast/strong, escalation rules, fallbacks, circuit breaker), playbooks.py (9.1), speech_filter.py (9.2),
    qualification.py (9.3), conversational lead capture in the first 30 s (name, work email, goal; free-mail flag).
 4. All 15 non-meeting tools implemented in demo_agent/tools with schema validation and unit tests.

TASK 1.7 Voice production
 1. Chosen pipeline from ADR 0002 with all settings in 04-worker.md section 10; fillers pre-generated per session language;
    language detection + mid-session switching; text chat path through the same loop.
 2. Latency spans and metrics (section 11). Turn.latency events.

TASK 1.8 Knowledge ingestion
 1. Ingestion service: URL, sitemap, file (pdf/docx/pptx/md/txt) parsing; heading-aware chunking ~500 tokens / 50 overlap;
    language tag; dedupe by content_hash; embeddings; status updates.
 2. POST /v1/knowledge/search (cosine via HNSW + trigram re-rank for exact terms); worker search_knowledge tool.
 3. Tests with sample docs in tests/data.

TASK 1.9 Product map + playbooks for our application
 1. Map import endpoint + JSON format documented in docs/runbooks/product-map-format.md.
 2. Create the map and 10 playbooks for our application sandbox. I will give you the sandbox URL, test account (in the dev vault)
    and the top 10 demo requests in docs/playbooks.md; if missing, stop and ask.
 3. Seed fixture-app map + 5 playbooks (08-testing-evals.md section 3).

TASK 1.10 Widget
 1. Everything in 06-frontend.md section 1: loader + lazy app, Shadow DOM, states table, data channel topics, reconnect,
    accessibility, programmatic API, ?demo=open.
 2. Size budget check in CI (fail if over). Vitest unit tests; Playwright E2E with fake providers (start, talk via injected audio,
    chat, end).

TASK 1.11 Post-processing and briefs
 1. Consumer of SessionCompleted: transcript cleanup (merge partials, speaker labels), brief via 05-prompts.md section 4
    validated against brief.json schema (retry once on schema failure), lead score, store, BriefReady.
 2. Delivery: email (HTML template) + Slack webhook; p95 <= 2 min.

TASK 1.12 Admin console v0
 1. Login (OIDC), Sessions list + detail (replay synced to transcript, events, reasoning, brief), Apps overview + map JSON editor
    with validation and publish, Personas, Knowledge, Live (list only). Per 06-frontend.md section 3.
 2. E2E tests for login, publish map, view session.

TASK 1.13 Observability
 1. Dashboards 1-4 and alerts from 07-infra-config.md section 4.
 2. Cost accounting with config/prices.yaml.

TASK 1.14 Evals
 1. Runner per 08-testing-evals.md section 5 with fake and live provider modes; simulated buyer model for `generate` turns.
 2. Scenario sets: core fixture (20), our app (20), grounding (10), guardrails (10), qualification (5), languages (5 for now),
    abuse (5). Baseline file. Nightly workflow.

EXIT CRITERIA (measure and report each):
- 20 internal testers complete demos; >= 80% sessions without unrecovered tool failure.
- Widget voice turn p50 <= 1.2 s over >= 100 live turns (Grafana screenshot or query result).
- Per-action success >= 98% on the eval suite; guardrail set 100%.
- Brief delivered <= 2 min after end in 95% of sessions.
- Session start to product visible <= 5 s p90.
```
