STATUS: IN_PROGRESS
Mode: keyless (no external provider keys in .env or environment; LLM, embeddings, STT, TTS, meetings, CRM, Slack, email all on local substitutes or fakes)
Current task: merge batches 15-21 in progress (follow-ups and 0.10)
Last updated: 2026-12-16T12:00:00Z

## Environment (this machine)
- Windows 11 work laptop, 8 CPU, no GPU. NOT the disposable Linux VM that README-AUTONOMOUS.md asks for (see HUMAN-TODO.md #1).
- Present: git, .NET SDK 8.0.428 (system), Node 26, npm 11, openssl.
- Installed by the build (user scope, no admin): uv 0.13.15 + GNU make 4.4.1 (winget), Python 3.12.16 (`uv python install`),
  .NET SDK 10.0.405 (checksum-verified zip in %USERPROFILE%\.dotnet10), Ollama 0.40.22 (winget, user scope) with models
  qwen3:4b-instruct, llama3.2:3b, qwen3:4b, Playwright Chromium (`uv run playwright install chromium`).
- Shell setup each run (Git Bash): prepend to PATH the winget package dirs for uv and make
  (%LOCALAPPDATA%\Microsoft\WinGet\Packages\astral-sh.uv_*, ezwinports.make_*\bin) and %USERPROFILE%\.dotnet10; set
  DOTNET_ROOT=%USERPROFILE%\.dotnet10. The winget "Links" folder does not exist on this machine.
- Missing and NOT installable without admin rights: Docker (Docker Desktop needs admin), therefore no Postgres/Redis/RabbitMQ/
  LiveKit/MinIO/Ollama containers. Everything that needs containers is written but unverified here (BLOCKERS.md B-001).

## Tasks
| Phase | Task | Status | Commit | Notes |
| --- | --- | --- | --- | --- |
| 0 | 0.1 Monorepo skeleton | DONE | a2b30a7 | `make help` works; CI workflows written but never run (no git remote) |
| 0 | 0.2 Contracts package | DONE | fec9be5 | 20 tools + 20 message schemas; py 90 tests, C# 13 tests pass; ADR 0006 |
| 0 | 0.3 Local infrastructure | DONE (runtime unverified) | e6dace4 | compose validated vs compose-spec schema; `make up` not run (B-001, B-002); ADR 0007 |
| 0 | 0.4 Fixture app | DONE | ff1545d | 31 unit (99% cov) + 12 Playwright tests pass; compose run unverified (B-001); ADR 0008 |
| 0 | 0.5 Browser control spike | DONE (8/10 criterion SKIPPED-NEEDS-HUMAN) | e296bbd | local models: best 5/10 tasks 3/3 (qwen3:4b-instruct), refusals 12/12; 276 tests; ADR 0009; docs/spikes/browser.md |
| 0 | 0.6 Voice spike | DONE (p50 criterion met by filler only; in-room, pipeline B SKIPPED-NEEDS-HUMAN) | dffb741 | local mode: vosk+piper first audio p50 1132 ms en / 1203 ms hi, answer p50 10.8 s (CPU LLM); barge-in 570-906 ms (B-004); ADR 0002; docs/spikes/voice.md |
| 0 | 0.7 Screen streaming spike | DONE (WebRTC leg, Xvfb SKIPPED-NEEDS-HUMAN) | b545322 | CDP 1280x800 21.3 fps, p99 70 ms paint -> LiveKit source; ADR 0003; docs/spikes/screen.md |
| 0 | 0.8 Meeting spike | DONE (fakes only; real calls SKIPPED-NEEDS-HUMAN) | e2209ba | RECALL_API_KEY empty; stage page + meeting mode on a fake transport, 21/21 replay events; ADR 0004 |
| 0 | 0.9 Model bake-off | DONE (local mode; 8/10 criterion SKIPPED-NEEDS-HUMAN, HUMAN-TODO 23) | 6b5f964 | qwen3:4b-instruct 15/30, qwen3:1.7b 15/30, llama3.2:3b 7/30, all 0/3 on real tasks a-e; defaults fast+strong qwen3:4b-instruct, classifier+fallback qwen3:1.7b, meeting addressed rules-first; ADR 0005 |
| 0 | 0.10 Phase 0 demo and report | TODO | | |
| 1 | 1.1 Database and migrations | DONE (Testcontainers path unverified: no Docker) | 34f6b76 | 19 tables, RLS forced on all tenant tables, composite tenant FKs, monthly session_events partitions; 32 unit + 26 DB integration tests on local Postgres 16 + pgvector; ADR 0011 |
| 1 | 1.2 Core.Api | DONE (orchestrator, worker jobs, ingestion return 503 until 1.4/1.5/1.7/1.8) | 2c16350 | 9 endpoint groups + OpenAPI with drift test; 116 unit + 89 integration tests (63 API) on local Postgres; 93.4% coverage of new code; code + security reviews applied (15 + 14 findings); ADR 0012 |
| 1 | 1.3 Gateway | DONE (Redis limiter tested only with fakes here: SKIPPED-NEEDS-HUMAN, HUMAN-TODO 20) | ba4099a | YARP routes, JWT, widget key/Origin/CORS, 2-stage rate limits (Redis Lua + breaker fallback), /d link page; Core.Api concurrency limits + forwarded headers; 149 unit + 115 integration tests; 94.8% coverage of new code; code + security reviews applied; ADR 0013 |
| 1 | 1.4 Orchestrator | DONE (RabbitMQ tests need Docker, Redis tested on fakeredis: SKIPPED-NEEDS-HUMAN, HUMAN-TODO 21) | 11c524b | Redis warm pool + 3 s assignment, LiveKit/worker tokens, heartbeat/completion/sweeper session status bound to the assignment record; RabbitMQ.Client messaging with dead-letter queue replaces MassTransit (owner-approved); 184 unit + 127 integration tests; 85.5% coverage of new code; code + security reviews applied (13 + 13 findings); ADR 0014 |
| 1 | 1.5 Worker production lifecycle | DONE (RabbitMQ bus and LiveKit room only against fakes: SKIPPED-NEEDS-HUMAN, HUMAN-TODO 22) | (merge) | State machine with enforced budgets, context endpoint on Core.Api with worker JWT, encrypted login cache, reset hook with address re-check, event batching + Core.Api ingest, SessionCompleted with usage/cost/artefacts (webm recording after sign-in), recovery pieces; 509 worker unit + browser tests, 7 new Core.Api tests; 96% coverage of new worker code; code (C#, Python) + security reviews applied (9 + 18 + 8 findings); ADR 0015 |
| 1 | 1.6 Agent brain | DONE (local mode; real-model quality SKIPPED-NEEDS-HUMAN, HUMAN-TODO 34) | 9ecf725 | playbook-first routing with param validation, streaming speech with sentence speech filter (rules 8/9), history compaction + running summary, fallback models, tool registry (record_qualification, search_knowledge, handoff_to_human); worker context now carries full playbooks next to 1.9 app_summary/sample_data; worker unit 771 pass, agent/tools/providers coverage 98%; ADR 0016 |
| 1 | 1.7 Voice production | DONE (in-room WebRTC check SKIPPED-NEEDS-HUMAN, HUMAN-TODO 39) | 882470d | live session assembly (live_agent, live_factory, brain, conversation, livekit_voice), turn timing + metrics (turn.latency, llm_first_token_ms, tts_first_audio_ms, observation_build_ms, tool.result latency_ms, playbook.finished, usage meter), recovery wired (LLM first-token 4 s fallback, voice reconnect -> text-only, captions-only when TTS down, silent re-login + 1 retry, browser crash reload, idle, abuse warn then end); new env VOICE_LANGUAGES, VOICE_TURN_DETECTOR, VOICE_MODELS_DIR; worker unit 916 pass after merge; ADR 0030 |
| 1 | 1.8 Knowledge ingestion | DONE (RabbitMQ/compose run SKIPPED-NEEDS-HUMAN, HUMAN-TODO 32; ingesting sweeper open, BLOCKERS B-006) | 3316b2c | DemoAgent.Ingestion (url/sitemap/file crawl, pdf/docx/pptx/md parsers, chunker), hybrid knowledge search in Core.Api, worker RAG client; embeddings ollama/bge-m3 1024 dims zero-padded; UrlPolicy -> Shared.Security; ADR 0017 |
| 1 | 1.9 Product map + playbooks | DONE (our-app sandbox map + 10 playbooks SKIPPED-NEEDS-HUMAN, HUMAN-TODO 31; ReDoS follow-up B-007) | c34dd84 | product map import/export format v1 with playbooks and login hints (migration 0003 MapImportFormat), worker loads v1 maps; fixture app only (docs/playbooks.md missing); ADR 0021 |
| 1 | 1.10 Widget | DONE (in-room check SKIPPED-NEEDS-HUMAN, HUMAN-TODO 28; size budget decision open, HUMAN-TODO 27, BLOCKERS B-005) | 06c7763 | loader + lazy app, shadow DOM UI states, data topics; 91 unit tests + fake-room Playwright E2E; loader 2.3 KB gz, app incl. livekit-client 154.9 KB gz (spec 150, gate 160); ADR 0018 |
| 1 | 1.11 Post-processing and briefs | DONE (Mailpit/RabbitMQ run SKIPPED-NEEDS-HUMAN, HUMAN-TODO 26) | 48f78d5 | briefs from SessionCompleted with lead score, email and Slack webhook delivery; IObjectStore moved to DemoAgent.Shared.Storage; C# unit tests 197 -> 279; ADR 0019 |
| 1 | 1.12 Admin console v0 | DONE (compose run SKIPPED-NEEDS-HUMAN, HUMAN-TODO 29) | d695922 | Angular app with OIDC sign-in, sessions, live, apps map editor, knowledge, personas; 72 unit tests + Playwright E2E (IdP/API faked); ADR 0020 |
| 1 | 1.13 Observability | DONE (Grafana/Prometheus run SKIPPED-NEEDS-HUMAN, HUMAN-TODO 25) | a941cdc | session metrics from events, worker metrics, cost per component; Grafana dashboards 1-4, 7 Prometheus alert rules, metrics catalogue; ADR 0022 |
| 1 | 1.14 Evals | DONE (live nightly SKIPPED-NEEDS-HUMAN, HUMAN-TODO 30) | 6b3bd4a | evals/runner with smoke/nightly scenario sets, fake providers, baseline + nightly workflow; 55 runner unit tests; ADR 0023 |
| 1 | Sarvam control-plane adapters (user request) | DONE (live smoke tests passed with the user's key; per-tenant page cap and Sarvam data-use policy open, HUMAN-TODO 42) | e7d9e19 | Sarvam Document AI parser for scans, images and non-Latin PDFs (DOC_PARSER_PROVIDER=sarvam, routing with local fallback, per-file and monthly per-tenant page caps), Sarvam embeddings (embeddinggemma-2, EMBEDDING_DIM=768), Sarvam brief LLM, Polly transient retries; usage column core.usage_monthly.doc_parse_pages (renumbered to migration 0007_doc_parse_usage, EF 20261216130000_DocParseUsage at merge); ADR 0037 |
| 1 | Sarvam worker adapters (user request) | DONE (API shapes unverified, live tests not run in the merge, stack-table change awaits approval: HUMAN-TODO 43) | 0123b48 | Sarvam LLM (sarvam/sarvam-105b), Saaras STT (REST + WebSocket), Bulbul TTS, EmbeddingGemma embeddings, generic OpenAI-compatible LLM endpoint (compat/<model>), wired into the live factory with shared SARVAM_BASE_URL; prices at an assumed 1 USD = 85 INR; worker unit 987 pass after merge; ADR 0036 |
| 1 | Exit: 20 internal testers | TODO | | human |
| 2 | 2.1 Meetings schema and service | DONE (Recall.ai real calls SKIPPED-NEEDS-HUMAN, HUMAN-TODO 33) | ddc19dc | meetings schema (renumbered to migration 0004_meetings at merge), bot service with state machine, Recall/fake transports, signed webhook + dedupe, Quartz one-shot scheduling; ADR 0024 |
| 2 | 2.2 Stage page | DONE (Linux baselines + real render SKIPPED-NEEDS-HUMAN, HUMAN-TODO 24) | 5639b7a | persona overlay, slide mode, paused pill; 22 unit + 5 Playwright E2E on Windows; render to stage_ready 238-418 ms (harness, no livekit-client); ADR 0025 |
| 2 | 2.3 Worker meeting mode | DONE (live meeting with Recall + relay SKIPPED-NEEDS-HUMAN, HUMAN-TODO 44; follow-ups B-015) | 9b403df | worker meeting mode: addressed detection, disclosure on join, pause/resume/stop recording/leave commands, meeting transport, opening slides; meeting replay 23/23 (docs/spikes/meetings/results-20261216-152223.json); worker unit 1069 pass after merge; ADR 0038 |
| 2 | 2.4 Slides | DONE (LibreOffice/PDFium in Docker SKIPPED-NEEDS-HUMAN, HUMAN-TODO 40; follow-ups B-013) | 05f3369 | deck upload/render API (/v1/decks), signed slide URLs (/v1/slides/{token}, HMAC 3 h), RenderDeck queue slides.render, Ingestion soffice converter + PDFium renderer, persona meeting_slides, worker present_slides tool; renumbered to migration 0006_slides at merge (EF 20261216120000_Slides after ExploreJobs, designer = snapshot); ADR 0032 |
| 2 | 2.5 Entry points | DONE (OAuth apps, Slack app and real-meeting joins SKIPPED-NEEDS-HUMAN, HUMAN-TODO 45; test gaps B-016) | 30e84a3 | meeting entry points: Slack /demo-agent command (signed, replay-safe), Google/Microsoft calendar connect + sync + auto-join for invited agent address, widget "Join my meeting instead", bot list; admin console Meetings page; migration 0008_meeting_entry_points (EF 20261216140000_MeetingEntryPoints, no model change); ADR 0034 |
| 2 | 2.6 Meeting briefs | DONE (live Zoom/Teams/Meet SKIPPED-NEEDS-HUMAN, HUMAN-TODO 35; follow-ups B-012) | e42c786 | meeting briefs with participants, talk time and questions; queue meeting.state.postprocessing; brief prompt v2; MeetingBotStateChanged carries tenant_id; ADR 0035 |
| 2 | 2.7 Tests and evals | DONE (merged; real-meeting exit criteria SKIPPED-NEEDS-HUMAN, HUMAN-TODO 50) | d9535aa | meeting replay/unit/integration tests, meetings eval suite (11/11, gate meetings_100, fake mode), Grafana dashboard 5 (meetings) and meeting alerts, live meeting test runbook (docs/runbooks/meetings-live-tests.md); ADR 0040 |
| 2 | Exit: 30 real meetings | SKIPPED-NEEDS-HUMAN (30 real meetings, voice p50 <= 1.8 s, interruptions < 5%, disclosure 100%: HUMAN-TODO 50) | | human |
| 3 | 3.1 Explorer | DONE (our-app throughput + real model + RabbitMQ hand-off SKIPPED-NEEDS-HUMAN, HUMAN-TODO 38; follow-ups B-010) | c51f0c9 | worker explorer mode (BFS crawl, page patterns, draft map, diff, playbook replay), explore jobs API + core.jobs with RLS (renumbered to migration 0005_explore_jobs, EF 20261216100000_ExploreJobs at merge), schedule skeleton; fixture 12 pages / 9 patterns in 12.6 s (~3,426 pages/h vs 150 target), 0 guardrail blocks; ADR 0031 |
| 3 | 3.2 Admin console onboarding and editors | DONE (merged; pages tested only against a stubbed API; decisions HUMAN-TODO 47; not built B-018) | 87897c2 | onboarding wizard, visual product map editor, persona/playbook/forbidden-rule editors, leads list, audit log view; admin console 128 unit + 6 Playwright e2e (API stubbed); ADR 0033 |
| 3 | 3.3 Integrations | DONE (CRM OAuth apps, live sandbox syncs and compose run SKIPPED-NEEDS-HUMAN, HUMAN-TODO 46; delivery-log UI not built, B-017) | 1102fa0 | integrations service: HubSpot, Salesforce, Zoho and Freshsales CRM connectors (fake by default, CRM_CONNECTORS=live), outbound webhooks, delivery log, persona booking_provider (admin console form keeps it); migration 0009_integrations (EF 20261216235900_Integrations); new C# code coverage 96.5%; ADR 0026 |
| 3 | 3.4 Languages | DONE (merged; native-speaker review and paid TTS/STT choice SKIPPED-NEEDS-HUMAN, HUMAN-TODO 48; gaps B-019) | 66c5542 | 26-language catalog, spoken lines and claim phrases per language, voice selection, per-language meeting disclosure passed to meeting mode, language eval scenarios (evals 119 tests, smoke suite 100% in fake mode); ADR 0039 |
| 3 | 3.5 Usage metering and plans | DONE (merged; plan allowances/overage policy decisions and real SMTP check SKIPPED-NEEDS-HUMAN, HUMAN-TODO 49) | 3f76c69 | usage metering per tenant/month, plans with minute allowances, usage alerts, hard stop, billing CSV export, admin console usage page; migration 0010_usage (EF 20261217000000_Usage); ADR 0027 |
| 3 | 3.6 Security hardening | DONE (cluster install SKIPPED-NEEDS-HUMAN, HUMAN-TODO 37; KEDA ScaledJob decision B-008; follow-ups B-009) | 02fcec2 | Helm chart (restricted pods, NetworkPolicies, lint/template in CI), Squid egress proxy + helper, widget CAPTCHA (429 captcha_required after 3 sessions/IP-hash/tenant/hour, fake verifier), retention job (RETENTION_JOB_ENABLED=false default), STRIDE threat model, security overview, red_team.yaml (20 scenarios, unrun); ADR 0028 |
| 3 | 3.7 Pilot readiness | DONE (Alertmanager run, pager/status-page choice SKIPPED-NEEDS-HUMAN, HUMAN-TODO 36; gaps B-011) | 72f8bc7 | Alertmanager on-call routing (page/warn/status page/heartbeat), meta-alerts, CI `alerting` job (amtool/promtool), pilot runbooks (onboarding, credentials, LOGIN_FAILED, provider outage, visitor deletion, alert routing); ADR 0029 |
| 3 | Follow-up: tenant and user admin API | DONE (login-provider setup and Docker/Mailpit end-to-end SKIPPED-NEEDS-HUMAN, HUMAN-TODO 51) | f992fa8 | tenant admin (ops role), user invitations by email, app login hints and TOTP (worker TOTP login via pyotp), test login / test playbook jobs via Orchestrator RunTestJob routed to the worker; migration 0011_tenant_admin (EF 20261218000000_TenantAdmin); closes the 3.7 gaps "no tenant/user creation API", "test endpoints 503", "login hints only via import", "totp_secret unused"; ADR 0041 |
| 3 | Follow-up: review fixes | DONE (brief prompt v3/v4 real-model evals SKIPPED-NEEDS-HUMAN, HUMAN-TODO 52) | 67b8cd6 | per-address webhook rate-limit buckets in the Gateway, brief prompts v3/v4 wrap untrusted session text (links removed, transcript masked), model-only qualification weight capped, spoken emails/phone numbers masked in PiiMask.Text; ADR 0046 |
| 3 | Follow-up: explorer hand-off | DONE (ADR review and Docker explore run SKIPPED-NEEDS-HUMAN, HUMAN-TODO 53) | 3f7c4e8 | explore/replay jobs handed to workers through the Orchestrator, progress to the job recorder, screenshots in the object store, untaken jobs failed after an hour, explorer uses the SECRET_STORE_KIND adapter, feature-grouping input wrapped in untrusted_screen; CDP screencast test re-enabled (waits on conditions); ADR 0043 |
| 3 | Follow-up: tenant access cache bound | DONE | a10eb90 | TenantAccess cache capped at 10,000 entries (drops expired, then closest-to-expiry entries; evicted entries re-read so suspension is still enforced); fix 1b53b85 makes its eviction test deterministic; ADR 0041 amendment |
| 3 | Follow-up: object store and retention | DONE (live MinIO test SKIPPED-NEEDS-HUMAN, HUMAN-TODO 54) | 105ca47 | S3-compatible IObjectStore (list, prefix delete); visitor artefact deletion; retention for event partitions, orphan screenshots, meeting URLs, orphan visitors and OAuth states; migration 0013_retention_partitions (EF 20261220000000_RetentionPartitions, no model change); ADR 0042 |
| 3 | Follow-up: config audit log and CAPTCHA UI | DONE (real CAPTCHA verifier SKIPPED-NEEDS-HUMAN, HUMAN-TODO 55) | b169fe0 | Config-change audit interceptor with redaction, RBAC matrix tests, CAPTCHA challenge in the 429 body and widget CAPTCHA UI, admin console CSP; fixes db61f5c (RBAC test knows the explore-worker scheme), 797496b (audit paging test filters by action), 0756215 (map contract validator precompiled, the CSP blocks Ajv runtime compile); ADR 0045 |
| 3 | Follow-up: egress proxy | DONE (Squid end to end SKIPPED-NEEDS-HUMAN, HUMAN-TODO 56; 2 HIGH review findings open, B-022) | 273b946 | Per-session and per-app egress allowlists written to Redis, Chromium through the egress proxy with per-session credentials and a minimal browser environment, grant revoked on cancel; ADR 0044 |
| 3 | Exit: 3 pilot tenants, pen test | TODO | | human |

## Current task working notes
Phase 0 merges in order 0.6 -> 0.10. 0.6, 0.7, 0.8 merged. 0.9 (branch phase0/task-0.9-model-bakeoff) is
committed; its bake-off run is in progress and then models.md + ADR 0005 are written. 0.10
(phase0/task-0.10-demo, built on 0.9) waits for that, then records docs/spikes/demo.mp4 and writes
docs/spikes/phase-0-report.md. Task 1.1 merged. Local Postgres 16 + pgvector runs without Docker on
127.0.0.1:5433 (`infra/scripts/local-postgres.sh start`); DB tests need TEST_POSTGRES_ADMIN_CONNECTION pointing at it
(superuser `postgres`, password POSTGRES_SUPERUSER_PASSWORD from .env); `make migrate DB_PORT=5433`. Task 1.2 merged:
Core.Api needs DEPLOYMENT_ENVIRONMENT=local/dev/test to use the file secret store; `make openapi` regenerates
packages/contracts/schemas/api/openapi.json.
Second Phase 1/2 merge batch (2026-12-16): 1.9 (c34dd84), 1.8 (3316b2c), 2.1 (ddc19dc), 1.14 (6b3bd4a). 2.1's
meetings SQL was renumbered to 0004_meetings_{up,down}.sql (EF migration 20261216090000_MeetingsSchema runs after
MapImportFormat; its designer model equals the snapshot); evals/runner uv.lock refreshed (36246a3). After the batch:
`make lint` and `make test` pass; migration up/down tests pass on local Postgres.

Merge batch 3 (2026-12-16): 1.6 (9ecf725), 2.6 (e42c786), 3.6 (02fcec2), 3.7 (72f8bc7), 3.1 (c51f0c9); 3.1's SQL
renumbered to 0005_explore_jobs (EF 20261216100000_ExploreJobs). Merge batch 4 (2026-12-16, resumed after the pause):
1.7 (882470d), 2.4 (05f3369); 2.4's SQL renumbered to 0006_slides (EF 20261216120000_Slides). Fixes: bfcb927 (DB
tests count core.jobs), ca83e69 (slides test mypy), 9102893 (admin-console PersonaRequest meeting_slides). After batch 4
on main: `make lint` and `make test` pass (worker 943 + 1 skipped, evals 55, C# unit 653, fixture 31, widget 91,
stage 26, admin console 72); C# integration incl. migration up/down 185/185 on local Postgres 5433.
Merge batch 5 (2026-12-16): Sarvam control-plane adapters (e7d9e19, branch phase1/task-sarvam-control-plane); SQL
renumbered to 0007_doc_parse_usage (EF 20261216130000_DocParseUsage after Slides, designer = snapshot); a72ff9c gives
three slow admin-console specs a 15 s timeout. After batch 5: `make lint` and `make test` pass (worker 943 + 1 skipped,
evals 55, C# unit 732, fixture 31, widget 91, stage 26, admin console 72); C# integration incl. migration up/down
188/188 (the Meetings* tests the branch saw fail during the Postgres shutdown pass). Live tests not run in the merge.
Merge batch 6 (2026-12-16): Sarvam worker adapters (0123b48, branch phase1/task-sarvam-worker, already contained
main; no conflicts, no fixes). After batch 6: `make lint` and `make test` pass (worker 987 + 1 skipped, evals 55,
C# unit 732, fixture 31, widget 91, stage 26, admin console 72); C# integration incl. migration up/down 188/188.
Merge batch 7 (2026-12-16): 2.3 worker meeting mode (9b403df, branch phase2/task-2.3-meeting-mode, already contained
main; no conflicts, no fixes). After batch 7: `make lint` and `make test` pass (worker 1069 + 1 skipped, evals 55,
C# unit 743, fixture 31, widget 91, stage 26, admin console 72); C# integration incl. migration up/down 190/190.
Merge batch 8 (2026-12-17): 2.5 entry points (30e84a3, branch phase2/task-2.5-entry-points, already contained main;
no conflicts). Fix f0f3660: a calendar test compared a rounded epoch with a truncated one (failed on half seconds).
After batch 8: `make lint` and `make test` pass (worker 1069 + 1 skipped, evals 55, C# unit 791, fixture 31, widget
97, stage 26, admin console 92); C# integration incl. migration up/down 202/202.
Merge batch 9 (2026-12-18): 3.3 integrations (1102fa0, branch phase3/task-3.3-integrations, already contained main;
no conflicts, no fixes; EF designer = snapshot). After batch 9: `make lint` passes; worker 1069 + 1 skipped, evals 55,
C# unit 934, fixture 31, widget 97, stage 26, admin console 93 (one send-bot-form spec timed out at 5 s in the
first run and passed on rerun, see B-013); C# integration incl. migration up/down 215/215.
Merge batch 10 (2026-12-19): 3.2 admin onboarding, editors, audit log (87897c2, branch phase3/task-3.2-admin-onboarding,
already contained main; no conflicts, no migrations, no fixes). After batch 10: `make lint` passes; worker 1069 + 1
skipped, evals 55, C# unit 938, fixture 31, widget 97, stage 26, admin console 128 unit + 6 Playwright e2e; C#
integration incl. migration up/down 224/224.
Merge batch 11 (2026-12-20): 3.4 languages (66c5542, branch phase3/task-3.4-languages, already contained main; no
conflicts, no migrations, no fixes). After batch 11: `make lint` passes; worker 1218 + 1 skipped, evals 119, C# unit
949, fixture 31, widget 97, stage 26, admin console 131 unit + 6 Playwright e2e; C# integration incl. migration
up/down 224/224; `make eval SUITE=smoke PROVIDERS=fake` passes all gates (guardrails 100%, smoke 100%, baseline ok).
Merge batch 12 (2026-12-20): 3.5 usage metering (3f76c69, branch phase3/task-3.5-usage-metering, already contained
main; no conflicts, no fixes; EF designer = snapshot). After batch 12: `make lint` passes; worker 1218 + 1 skipped,
evals 119, C# unit 979 (incl. OpenAPI drift), fixture 31, widget 97, stage 26, admin console 150 unit + 8 Playwright
e2e; C# integration incl. migration up/down 234/234 (ConcurrencyApiTests plan-limit test passed in the full run);
eval smoke (fake) all gates ok.
Merge batch 13 (2026-12-21): 2.7 meeting tests and evals (d9535aa, branch phase2/task-2.7-meeting-tests-evals,
already contained main; no conflicts). Fix d97c664: worker integration test_fixture_reset_hook called the local
http fixture hook without allow_private, so the https rule (kept unchanged) refused it; the test now calls it as a
dev environment does and also asserts the refusal. It had never run in `make test` (unit only). After batch 13:
`make lint` passes; worker unit 1227 + 1 skipped, worker integration 46/46, evals 135 (+1 deselected), eval smoke
and meetings (11/11, gate meetings_100) ok in fake mode, C# unit 981, C# integration incl. migration up/down
238/238, admin console 150 unit + 8 e2e, widget 97, stage 26, fixture 31.
Merge batch 14 (2026-12-22): tenant/user admin API follow-up (f992fa8, branch phase3/task-fu-tenant-admin-api,
already contained main; no conflicts, no fixes; EF designer = snapshot). After batch 14: `make lint` passes; worker
unit 1250 + 1 skipped, worker integration 46 (45 + test_live_voice barge-in test failed once at the 3.0 s latency
limit during a slow 16-min run, passed alone; B-020), evals 135, eval smoke and meetings 11/11 ok (fake), C# unit
1004, C# integration incl. migration up/down 248/248, admin console 150 unit + 8 e2e, widget 97, stage 26, fixture 31.
Merge batch 15 (2026-12-22): review fixes follow-up (67b8cd6, phase3/task-fu-review-fixes; no conflicts, no fixes).
After it: lint ok; worker unit 1250 + 1 skipped, worker integration 46, evals 135, eval smoke + meetings 11/11 ok,
C# unit 1051, C# integration 248, admin console 150 + 8 e2e (map-designer e2e flaked once, passed on rerun; B-013),
widget 97, stage 26, fixture 31.
Merge batch 16 (2026-12-22): explorer hand-off follow-up (3f7c4e8, phase3/task-fu-explorer-handoff; no conflicts, no
fixes). After it: lint ok; worker unit 1286 (0 skipped: the re-enabled screencast test passes), worker integration 46,
evals 135, smoke + meetings 11/11 ok, C# unit 1069, C# integration 255, admin console 150 + 8 e2e, widget 97, stage
26, fixture 31.
Merge batch 17 (2026-12-22): tenant access cache bound (a10eb90, phase3/task-fu-tenant-access-cache; no conflicts).
Fix 1b53b85: TenantAccessCacheTests.SuspensionIsEnforcedAfterEviction failed every run on main because all entries
had equal expiry and ties were evicted in hash order (random GUIDs); the test now advances the clock per read.
C# unit DeckRenderJobTests.Missing_upload_and_timeout_fail_with_a_message failed in 2 of 4 full runs and never alone
(B-021). After it: lint ok; worker unit 1286, worker integration 46, evals 135, smoke + meetings 11/11 ok, C# unit
1075, C# integration 255, admin console 150 + 8 e2e, widget 97, stage 26, fixture 31.
Merge batch 18 (2026-12-22): object store and retention (105ca47, phase3/task-fu-objectstore-retention; no conflicts;
EF snapshot unchanged, latest designer still equals it). After it: lint ok; worker unit 1286, worker integration 46,
evals 135, smoke + meetings 11/11 ok, C# unit 1122, C# integration 264 (MigrationTests, Retention* and PrivacyApi
included, no timeouts), admin console 150 + 8 e2e, widget 97, stage 26, fixture 31.
Merge batch 19 (2026-12-23): config audit log and CAPTCHA (b169fe0, phase3/task-fu-audit-captcha; no conflicts, no
migrations). Three merge fixes: db61f5c, 797496b, 0756215 (the new CSP, script-src 'self', broke the map editor's
validation in admin e2e map-designer and publish-map; the validator is now Ajv standalone code generated by
`npm run contracts` and checked by lint). After them: lint ok (admin console lint rerun after the fix); C# unit 1172
(only the known HttpResourceFetcher '/away' flake failed once, B-021); C# integration 355 in the full run before the
fixes (only the audit paging test failed), then the Onboarding/ConfigAudit/Rbac classes 96/96 after them; admin
console 150 unit (meetings and onboarding page specs timed out under machine load and pass alone, B-021) + 9 e2e;
widget 113, stage ok, fixture 31; worker unit 1286, worker integration 46, evals 135, smoke + meetings 11/11 ok
(worker and evals untouched by the fixes). The full C# integration suite was not rerun after the fixes.
Merge batch 20 (2026-12-23): egress proxy (273b946, phase3/task-fu-egress-proxy). One conflict in CoreApiSetup.cs:
kept the branch's AddEgressAllowlist and main's ADR 0043 explore-jobs doc comment. After it: lint ok (rerun after a
timeout under machine load); worker unit 1318 (test_egress.py and test_lifecycle.py included), worker integration 46,
evals 135, smoke + meetings 11/11 ok, C# unit 1185, C# integration 359, admin console 150 + 9 e2e, widget 113, stage
26, fixture 31.
Still paused: worktrees in .worktrees/ (fu-hardening;
several have uncommitted work). Then 2.7,
0.10 and FINAL-REPORT.md.

## Assumptions
- A1: Repo root is `D:\AI AGENT\demo-agent-kit` (the unpacked kit). docs/spec.md was not supplied; CLAUDE.md and docs/build/* are
  treated as the full spec (HUMAN-TODO.md #2).
- A2: .NET 10 LTS (per-user SDK) is used for the control plane (ADR 0001).
- A4: Queue messages require the envelope fields; the 01-contracts.md examples were extended with them (ADR 0006).
- A5: Test assertions use plain xUnit asserts instead of FluentAssertions (licence; ADR 0006).
- A6: Seed credential ref for the fixture app is `dev/fixture/login` (02-database.md section 5); the dev vault holds it.
- A7: Fixture app is TypeScript run by Node type stripping, no framework (ADR 0008).
- A3: Shell scripts (gen-*.sh, Makefile) are run with Git Bash on Windows and plain bash on Linux.
- A8: Browser bench runs seed one greeting exchange so the prompt's first-turn rule (ask name and role) does not replace
  the task (docs/spikes/browser.md).
- A9: llama3.2:3b ran 1 of 3 browser-bench runs (6-8 min per failed demo task on CPU); qwen3:4b-instruct ran all 3.

## Measured numbers (label local-mode vs real-provider)
- 0.5 browser control, local-mode (Ollama CPU): qwen3:4b-instruct 5/10 tasks 3/3, 17/30 runs, refusals 12/12,
  1.1 tool calls/run, median 77 s per demo task; llama3.2:3b (1 run) 3/10. Fixture login 188-243 ms (median).
- 0.6 voice, local-mode (CPU): see docs/spikes/voice.md. Best vosk+piper: first audio (filler) p50 1132 / p90 2281 ms
  en, 1203 / 1899 ms hi; answer p50 10.8 s en, 29.4 s hi; barge-in stop p50 570-828 ms.
- 0.7 screen, local-mode: CDP 1280x800 21.3 fps (20 fps cap), paint -> LiveKit source p50 41-54 / p99 58-70 ms.

## Decisions (ADR links)
- docs/adr/0001-repo-and-toolchain.md
- docs/adr/0002-voice-pipeline.md
- docs/adr/0003-screen-capture.md
- docs/adr/0004-meeting-transport.md
- docs/adr/0006-contracts-codegen.md
- docs/adr/0007-local-infra.md
- docs/adr/0008-fixture-app-stack.md
- docs/adr/0009-browser-control.md
- docs/adr/0011-database-migrations.md
- docs/adr/0012-core-api.md
- docs/adr/0013-gateway.md
- docs/adr/0005-models.md
- docs/adr/0014-orchestrator.md
- docs/adr/0015-worker-lifecycle.md
- docs/adr/0018-widget.md
- docs/adr/0019-post-processing-and-briefs.md
- docs/adr/0020-admin-console-v0.md
- docs/adr/0022-observability.md
- docs/adr/0025-stage-page.md
- ADR 0010 comes with task 0.10.
