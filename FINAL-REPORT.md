# FINAL REPORT: AI Demo Agent build (DRAFT)

> **Status: DRAFT.** Written on 2026-12-22 from `main` at `f992fa8`. Several branches are still being
> finished, so some sections will change. Everything still open is listed in
> [Pending at time of writing](#pending-at-time-of-writing). Update that section first, then the sections it
> points to.
>
> Sources: `PROGRESS.md`, `BLOCKERS.md`, `HUMAN-TODO.md`, `CLAUDE.md`, `docs/adr/*`, `docs/spikes/*`,
> `prompts/phase-*.md` and `git log main`. Where this report and those files disagree, those files win.
> This report contains no secret values. It names environment variables only.

## Contents
1. [Summary](#1-summary)
2. [What was built](#2-what-was-built)
3. [Architecture overview](#3-architecture-overview)
4. [Test and eval results](#4-test-and-eval-results)
5. [Measured latency and cost](#5-measured-latency-and-cost)
6. [Exit criteria per phase](#6-exit-criteria-per-phase)
7. [Open blockers](#7-open-blockers)
8. [What a person must do](#8-what-a-person-must-do)
9. [External keys and accounts for production](#9-external-keys-and-accounts-for-production)
10. [Costs](#10-costs)
11. [Risks and recommended next steps](#11-risks-and-recommended-next-steps)
12. [How to run it locally](#12-how-to-run-it-locally)
13. [Pending at time of writing](#pending-at-time-of-writing)

---

## 1. Summary

- **37 of 38 build tasks are merged** into `main`, plus two Sarvam adapter tasks and one follow-up (tenant and
  user admin API). Only task **0.10** (Phase 0 demo recording and report) is left.
- The build ran in **keyless mode**. No external provider key was in `.env` or the environment, except a Sarvam
  key the user supplied for the Sarvam smoke tests. LLM, embeddings, speech, meetings, CRM, Slack and email all
  run on local substitutes or fakes.
- The build machine was a **Windows work laptop without Docker or admin rights**, not the Linux VM that
  `README-AUTONOMOUS.md` asks for. So `make up`, the compose stack and the Testcontainers tests never ran here.
  A local PostgreSQL 16 + pgvector (no Docker) was used for database tests.
- `make lint` and `make test` pass on `main` after every merge batch. C# integration tests (incl. migration
  up/down) pass against the local PostgreSQL.
- **No exit criterion that needs real people, real meetings or real provider keys is met yet.** Those are marked
  SKIPPED-NEEDS-HUMAN, with steps in `HUMAN-TODO.md`.
- Local-mode numbers (CPU models on a laptop) are **not** production numbers. Treat them as a floor.

## 2. What was built

Commit = the merge commit on `main` (first-parent). "Human part" points to `HUMAN-TODO.md` items.

### Phase 0: spikes and foundations

| Task | What | Merge | Status | Human part |
| --- | --- | --- | --- | --- |
| 0.1 | Monorepo skeleton, Makefile, CI workflows (never run: no git remote) | `a2b30a7` | Done | 1 |
| 0.2 | Contracts package: 20 tool + 20 message JSON Schemas, C# and Python codegen | `fec9be5` | Done | |
| 0.3 | Local infrastructure (docker compose) | `e6dace4` | Done, runtime unverified | 4, 7 |
| 0.4 | Fixture app (deterministic target app) | `ff1545d` | Done | |
| 0.5 | Browser control spike | `cd6bd00` | Done, 8/10 criterion SKIPPED-NEEDS-HUMAN | 8 |
| 0.6 | Voice spike | `9a995a0` | Done, p50 met by filler only; in-room SKIPPED-NEEDS-HUMAN | 10, 11, 13 |
| 0.7 | Screen streaming spike | `9c1d93f` | Done (WebRTC leg); Xvfb SKIPPED-NEEDS-HUMAN | 14 |
| 0.8 | Meeting spike (fake transport only) | `ced20b7` | Done; real calls SKIPPED-NEEDS-HUMAN | 15 |
| 0.9 | Model bake-off (local models) | `6b5f964` | Done; 8/10 criterion SKIPPED-NEEDS-HUMAN | 23 |
| 0.10 | Phase 0 demo recording and report | not merged | **Pending** | |

### Phase 1: widget MVP

| Task | What | Merge | Status | Human part |
| --- | --- | --- | --- | --- |
| 1.1 | Database and migrations (19 tables, forced RLS, partitions) | `def79fb` | Done; Testcontainers path unverified | 17 |
| 1.2 | Core.Api (9 endpoint groups, OpenAPI drift test) | `cd39508` | Done | 18, 19 |
| 1.3 | Gateway (YARP, JWT, widget key, rate limits) | `033c98d` | Done; Redis limiter only on fakes | 20 |
| 1.4 | Orchestrator (warm pool, assignment, tokens, RabbitMQ.Client) | `3aaa2a9` | Done; RabbitMQ/Redis on fakes | 21 |
| 1.5 | Worker production lifecycle | `082cf59` | Done; bus and LiveKit on fakes | 22 |
| 1.6 | Agent brain (playbook-first routing, speech filter, fallback models) | `9ecf725` | Done (local mode) | 34 |
| 1.7 | Voice production (live session, turn metrics, recovery) | `882470d` | Done; in-room check SKIPPED-NEEDS-HUMAN | 39 |
| 1.8 | Knowledge ingestion and hybrid search | `3316b2c` | Done; compose run SKIPPED-NEEDS-HUMAN | 32 |
| 1.9 | Product map import/export v1 and playbooks | `c34dd84` | Done (fixture app only) | 31 |
| 1.10 | Widget (loader + lazy app, Shadow DOM) | `06c7763` | Done; size budget decision open | 27, 28 |
| 1.11 | Post-processing and briefs (email, Slack webhook) | `48f78d5` | Done | 26 |
| 1.12 | Admin console v0 (Angular) | `d695922` | Done | 29 |
| 1.13 | Observability (dashboards 1-4, 7 alert rules) | `a941cdc` | Done | 25 |
| 1.14 | Eval runner and scenarios | `6b3bd4a` | Done; live nightly SKIPPED-NEEDS-HUMAN | 30 |
| extra | Sarvam control-plane adapters (doc parser, embeddings, brief LLM) | `e7d9e19` | Done; live smoke passed with user's key | 42 |
| extra | Sarvam worker adapters (LLM, STT, TTS, embeddings, OpenAI-compatible endpoint) | `0123b48` | Done; API shapes unverified | 43 |

### Phase 2: meetings

| Task | What | Merge | Status | Human part |
| --- | --- | --- | --- | --- |
| 2.1 | Meetings schema and bot service (Recall + fake transport) | `ddc19dc` | Done; real calls SKIPPED-NEEDS-HUMAN | 33 |
| 2.2 | Stage page | `5639b7a` | Done; Linux baselines SKIPPED-NEEDS-HUMAN | 24 |
| 2.3 | Worker meeting mode (addressed detection, disclosure, commands) | `9b403df` | Done; live meeting SKIPPED-NEEDS-HUMAN | 44 |
| 2.4 | Slides (deck upload, render, `present_slides`) | `05f3369` | Done; Docker render SKIPPED-NEEDS-HUMAN | 40 |
| 2.5 | Entry points (Slack command, calendar auto-join, widget join, console) | `30e84a3` | Done; OAuth apps SKIPPED-NEEDS-HUMAN | 45 |
| 2.6 | Meeting briefs | `e42c786` | Done; live platforms SKIPPED-NEEDS-HUMAN | 35 |
| 2.7 | Meeting tests, evals, dashboard 5, meeting alerts | `d9535aa` | Done; real-meeting exit SKIPPED-NEEDS-HUMAN | 50 |

### Phase 3: multi-tenant GA

| Task | What | Merge | Status | Human part |
| --- | --- | --- | --- | --- |
| 3.1 | Explorer (BFS crawl, draft map, diff, playbook replay) | `c51f0c9` | Done; hand-off is a stub | 38 |
| 3.2 | Admin onboarding wizard, editors, leads, audit log view | `87897c2` | Done; tested on stubbed API only | 47 |
| 3.3 | Integrations (HubSpot, Salesforce, Zoho, Freshsales, webhooks) | `1102fa0` | Done; fake by default | 46 |
| 3.4 | Languages (26-language catalog) | `66c5542` | Done; native review SKIPPED-NEEDS-HUMAN | 48 |
| 3.5 | Usage metering, plans, alerts, hard stop, billing CSV | `3f76c69` | Done | 49 |
| 3.6 | Security hardening (Helm, egress proxy, CAPTCHA, retention, threat model) | `02fcec2` | Done; cluster install SKIPPED-NEEDS-HUMAN | 37 |
| 3.7 | Pilot readiness (Alertmanager routing, runbooks) | `72f8bc7` | Done; pager choice SKIPPED-NEEDS-HUMAN | 36 |
| follow-up | Tenant and user admin API, login hints, TOTP, test jobs (ADR 0041) | `f992fa8` | Merged | |

## 3. Architecture overview

The product is a voice-led agent that signs in to a target app, drives it in headless Chromium, streams the
screen to the buyer and answers out loud. The same agent can join Zoom, Teams and Meet calls.

| Part | Tech | What it does | ADRs |
| --- | --- | --- | --- |
| Gateway | .NET, YARP | Public entry: JWT, widget key, CORS, rate limits | [0013](docs/adr/0013-gateway.md) |
| Core.Api | ASP.NET Core, EF Core | Tenants, apps, maps, personas, knowledge, sessions, leads | [0012](docs/adr/0012-core-api.md), [0041](docs/adr/0041-tenant-admin-and-test-endpoints.md) |
| Orchestrator | .NET, Redis, RabbitMQ | Warm worker pool, assignment, tokens, recycling | [0014](docs/adr/0014-orchestrator.md) |
| Worker | Python, LiveKit Agents, Playwright | One container per session: browser, voice, agent loop | [0015](docs/adr/0015-worker-lifecycle.md), [0016](docs/adr/0016-agent-brain.md), [0009](docs/adr/0009-browser-control.md), [0030](docs/adr/0030-voice-production.md) |
| Meetings | .NET, Recall.ai | Meeting bots behind `IMeetingTransport` | [0004](docs/adr/0004-meeting-transport.md), [0024](docs/adr/0024-meetings-service.md), [0038](docs/adr/0038-meeting-mode.md), [0034](docs/adr/0034-meeting-entry-points.md) |
| Ingestion | .NET | Crawl, parse, chunk, embed; slide rendering | [0017](docs/adr/0017-knowledge-ingestion.md), [0032](docs/adr/0032-slides.md) |
| PostProcessing | .NET | Briefs, lead score, delivery | [0019](docs/adr/0019-post-processing-and-briefs.md), [0035](docs/adr/0035-meeting-briefs.md) |
| Integrations | .NET | CRM connectors, outbound webhooks | [0026](docs/adr/0026-integrations.md) |
| Widget / stage | TypeScript, Vite, livekit-client | Buyer UI; meeting screen page | [0018](docs/adr/0018-widget.md), [0025](docs/adr/0025-stage-page.md) |
| Admin console | Angular | Tenant setup, editors, sessions, usage | [0020](docs/adr/0020-admin-console-v0.md), [0033](docs/adr/0033-admin-onboarding-and-editors.md) |
| Data | PostgreSQL 16 + pgvector, RLS | Tenant isolation in the database | [0011](docs/adr/0011-database-migrations.md) |
| Observability | OTel, Prometheus, Grafana, Alertmanager | Dashboards 1-5, alerts, on-call routing | [0022](docs/adr/0022-observability.md), [0029](docs/adr/0029-alert-routing-and-status-page.md) |

Cross-cutting decisions:
- Repo and toolchain (.NET 10 LTS, uv): [0001](docs/adr/0001-repo-and-toolchain.md); contracts and codegen:
  [0006](docs/adr/0006-contracts-codegen.md); local infra: [0007](docs/adr/0007-local-infra.md); fixture app:
  [0008](docs/adr/0008-fixture-app-stack.md).
- Voice pipeline: [0002](docs/adr/0002-voice-pipeline.md); screen capture: [0003](docs/adr/0003-screen-capture.md);
  models: [0005](docs/adr/0005-models.md); languages: [0039](docs/adr/0039-languages.md).
- Product map format: [0021](docs/adr/0021-product-map-import-format.md); explorer: [0031](docs/adr/0031-explorer.md).
- Evals: [0023](docs/adr/0023-eval-runner.md), [0040](docs/adr/0040-meeting-tests-evals.md); usage and plans:
  [0027](docs/adr/0027-usage-metering-and-plans.md); security: [0028](docs/adr/0028-security-hardening.md),
  `docs/security-overview.md`.
- Sarvam providers: [0036](docs/adr/0036-sarvam-worker-providers.md), [0037](docs/adr/0037-sarvam-control-plane.md).
- ADR 0010 is reserved for task 0.10. ADRs 0042-0044 live on follow-up branches (not on `main` yet).

Key hard rules the design enforces: the LLM acts only through typed tools; every action passes a guardrail
check; navigation only inside the app's URL allowlist; credentials never reach prompts or logs; one worker per
session; `tenant_id` only from a validated token, with RLS on every tenant table.

## 4. Test and eval results

Latest counts, from `PROGRESS.md` after merge batch 13 (2026-12-21, `main` at `d97c664`). The tenant-admin
follow-up (`f992fa8`) was merged after that; its counts are **not yet recorded** in `PROGRESS.md`.

| Suite | Result |
| --- | --- |
| `make lint` | pass |
| Worker unit | 1227 pass, 1 skipped (B-010 screencast timing) |
| Worker integration | 46/46 |
| C# unit | 981 |
| C# integration (incl. migration up/down) | 238/238, on local PostgreSQL 16 (not Testcontainers) |
| Evals runner tests | 135 (+1 deselected) |
| Admin console | 150 unit + 8 Playwright e2e (API stubbed) |
| Widget | 97 |
| Stage | 26 |
| Fixture app | 31 |
| Eval smoke suite | all gates pass (guardrails 100%, smoke 100%) **in fake-provider mode** |
| Eval meetings suite | 11/11, gate `meetings_100` **in fake mode** |
| Meeting replay | 23/23 (fake transport) |

**Which numbers are local-mode or fake:** every eval result above uses fake providers. All latency and model
numbers in section 5 are local-mode (CPU, Ollama, Vosk/Piper). No eval has run against a real LLM. Tests that
need Docker (Testcontainers, RabbitMQ, real Redis) have not run.

## 5. Measured latency and cost

All **local-mode** (Windows laptop, 8 CPU, no GPU). None were measured with real providers.

| Area | Measure | Result |
| --- | --- | --- |
| Browser control (0.5) | qwen3:4b-instruct, tasks passing 3/3 | 5/10 (target 8/10); refusals 12/12 |
| Model bake-off (0.9) | best local model | 15/30 runs; 0/3 on real tasks a-e |
| Voice (0.6) | first audio (filler) p50 / p90 | 1132 / 2281 ms en; 1203 / 1899 ms hi |
| Voice (0.6) | full answer p50 | 10.8 s en; 29.4 s hi (CPU LLM) |
| Voice (0.6) | barge-in stop p50 | 570-906 ms (includes 0.5 s interruption gate, B-004) |
| Screen (0.7) | CDP 1280x800 | 21.3 fps; paint to LiveKit source p99 58-70 ms |
| Stage page (2.2) | render to `stage_ready` | 238-418 ms (harness, no livekit-client) |
| Explorer (3.1) | fixture app | 12 pages in 12.6 s (about 3,426 pages/h, target 150) |
| Fixture login | median | 188-243 ms |

Cost per session was **not measured** with real providers. The worker has a cost meter and
`apps/worker/config/prices.yaml`; Sarvam prices there use an assumed 1 USD = 85 INR (HUMAN-TODO 43).

## 6. Exit criteria per phase

Legend: **Met**, **Partly met**, **SKIPPED-NEEDS-HUMAN** (steps in `HUMAN-TODO.md`), **Pending** (work still open).

### Phase 0
| Criterion | Status | Notes |
| --- | --- | --- |
| All task "Done when" conditions met | Partly met | 0.5 and 0.9 miss 8/10 locally; 0.6 p50 met by filler only; 0.10 pending |
| 5 ADRs written | Met | ADRs 0002-0005, 0009 (and more) |
| `make up` green | SKIPPED-NEEDS-HUMAN | No Docker (B-001); HUMAN-TODO 4, 7 |
| `make test` green | Met | Every merge batch |

### Phase 1
| Criterion | Status | Notes |
| --- | --- | --- |
| 20 internal testers; >= 80% sessions without unrecovered tool failure | SKIPPED-NEEDS-HUMAN | Needs people and the compose stack |
| Widget voice turn p50 <= 1.2 s over >= 100 live turns | SKIPPED-NEEDS-HUMAN | Local answer p50 10.8 s; needs real STT/LLM/TTS (HUMAN-TODO 13, 39) |
| Per-action success >= 98% on eval suite; guardrails 100% | Partly met | Fake mode: smoke 100%, guardrails 100%; live nightly not run (HUMAN-TODO 30) |
| Brief delivered <= 2 min after end in 95% | SKIPPED-NEEDS-HUMAN | HUMAN-TODO 26 |
| Session start to product visible <= 5 s p90 | SKIPPED-NEEDS-HUMAN | Needs compose + WebRTC (HUMAN-TODO 22) |

### Phase 2
| Criterion | Status | Notes |
| --- | --- | --- |
| 30 real meetings across Zoom, Teams, Meet with a rep | SKIPPED-NEEDS-HUMAN | Needs Recall key and meeting relay (B-015); HUMAN-TODO 50 |
| Meeting voice turn p50 <= 1.8 s; interruptions < 5% | SKIPPED-NEEDS-HUMAN | HUMAN-TODO 50 |
| Disclosure 100%; pause/resume/stop recording/leave 100% | Partly met | 100% on fake transport and replay; live not run |
| Waiting-room timeout and removal handled, brief still produced | Partly met | Fake scenarios and integration tests; live check HUMAN-TODO 35 |

### Phase 3
| Criterion | Status | Notes |
| --- | --- | --- |
| 3 pilot tenants, each onboarded in <= 1 working day | SKIPPED-NEEDS-HUMAN | Wizard built; no pilots |
| Phase 1 and 2 thresholds still met on nightly suite | Partly met | Fake-mode suites pass; live nightly not run |
| No high-severity pen-test findings open | SKIPPED-NEEDS-HUMAN | No pen test yet; `red_team.yaml` unrun (B-009) |

## 7. Open blockers

From `BLOCKERS.md`. Several code follow-ups are being worked on now (see Pending).

| ID | Blocker | Type | Being addressed by |
| --- | --- | --- | --- |
| B-001 | No Docker on the build machine | Environment | HUMAN-TODO 1, 4 |
| B-002 | Some image tags (MinIO, mc, oidc-server-mock, uv) unverified | Environment | HUMAN-TODO 7 |
| B-003 | Firewall blocks WebRTC to local LiveKit | Environment | HUMAN-TODO 10 |
| B-004 | Barge-in 300 ms target conflicts with 0.5 s interruption gate | Decision | HUMAN-TODO 11 |
| B-005 | Widget bundle 154.9 KB gz vs 150 KB budget | Decision | HUMAN-TODO 27 |
| B-006 | Knowledge sources stuck in `ingesting` never retried | Code | hardening branch |
| B-007 | Guardrail `name_regex` has no ReDoS protection | Code | hardening branch |
| B-008 | Workers as KEDA ScaledJob, spec says Deployment | Decision | HUMAN-TODO 37 |
| B-009 | Security follow-ups (egress allowlist, retention, audit, CAPTCHA UI, red team) | Code | egress, object store/retention, audit/CAPTCHA branches |
| B-010 | Explorer hand-off stub; skipped screencast test | Code | explorer hand-off branch |
| B-011 | Pilot gaps (tenant API, test endpoints, unused keys, status relay) | Code | partly closed by `f992fa8` (ADR 0041); rest open |
| B-012 | Meeting brief follow-ups (participants, retry, unmasked transcript) | Code | open |
| B-013 | Slides/voice follow-ups; slow flaky specs | Code | open |
| B-014 | Ops role must be isolated to the widget-key resolver | Config | HUMAN-TODO 41 |
| B-015 | Meeting relay not built; zoom not re-applied after crash | Code | open |
| B-016 | Meeting entry point test gaps | Code | open |
| B-017 | No integrations/webhooks/delivery-log UI | Decision + code | HUMAN-TODO 46 |
| B-018 | Admin console pieces not built in 3.2 | Code | open |
| B-019 | Voice speaks only en/hi locally; other gaps | Code + provider | HUMAN-TODO 48 |

_Update this table when the follow-up branches merge: mark closed blockers and link the merge commit._

## 8. What a person must do

Grouped and ordered by priority. Numbers are `HUMAN-TODO.md` items; follow the steps there.

### P0: unblock everything else
- **1, 4, 7** Run the build on a Linux VM with Docker; `make up`; fix any failing image tag (B-002).
- **2, 3, 31** Add `docs/spec.md`; add the real sandbox URL, a test account (into the dev vault) and the top 10
  demo requests in `docs/playbooks.md`; import our app's product map.
- **6, 8, 13, 23, 34** Add real provider keys and re-run the browser bench, voice spike, model bake-off and smoke
  evals. Choose production models and voice providers.
- **42, 43** Before real customer data goes to Sarvam: check its retention and training-use policy (DPA). Approve
  or reject the CLAUDE.md stack-table change for Sarvam and OpenAI-compatible endpoints.

### P1: verify on Docker / WebRTC (code written, never run here)
- **10, 14, 22, 28, 39** In-room voice, screen, worker lifecycle and widget checks with LiveKit.
- **17, 20, 21, 32, 33, 40** Integration tests with Testcontainers, Redis, RabbitMQ; ingestion; slides render;
  meetings container.
- **24, 25, 26, 29, 36** Stage Linux baselines; Grafana/Prometheus; briefs in Mailpit; admin console sign-in
  (fix issuer mismatch first); Alertmanager routing.

### P2: real meetings and pilots
- **15, 33, 35, 44, 45, 50** Recall.ai key; live meetings on Zoom, Teams, Meet; OAuth apps for calendars; Slack
  app; 30 real meetings for the Phase 2 exit.
- **46** CRM OAuth apps and live sandbox syncs.
- Phase 1 exit: 20 internal testers. Phase 3 exit: 3 pilot tenants and a pen test.

### Decisions only the owner can make
| Item | Decision |
| --- | --- |
| 11 | Barge-in target: 300 ms or the 0.5 s gate |
| 18 | Visitor emails visible to viewers; private-network target apps |
| 20 | Plan concurrency limits (assumed 2 / 5 / 20) |
| 27 | Widget size budget: accept 160 KB or require lighter transport |
| 37 | CAPTCHA provider; worker workload kind (B-008) |
| 36 | Pager and status-page provider; automatic or manual status updates |
| 42 | Sarvam doc page cap: one global value or per tenant |
| 46 | Build integrations/webhooks/delivery-log screens or not |
| 47 | Masking of visitor and actor emails; onboarding time unit |
| 48 | Tenant disclosure replaces or appends; paid TTS/STT for 24 languages |
| 49 | Plan allowances (300 / 1500 / 10000 / 1000 min) and overage policy |

### Before any cloud deployment
- **19** Vault adapter (`SECRET_STORE_KIND`), `PUBLIC_BASE_URL`, https OIDC authority.
- **20** `GATEWAY_TRUSTED_PROXIES`, `INTERNAL_TRUSTED_NETWORKS`, NetworkPolicy, `AllowedHosts`; keep share-link
  paths out of access logs.
- **21** Per-worker RabbitMQ users, per-service env files, TLS for PostgreSQL, Redis, RabbitMQ.
- **37, 41** KEDA, CSI secrets driver, NetworkPolicy CNI, egress-proxy image; ops role isolation (B-014).
- **40, 49** Real `SLIDE_URL_SIGNING_KEY`; `PLAN_MINUTES_ALLOWANCE` in the Helm chart.

### Laptop clean-up (IT policy)
- **5, 9, 12, 16** Remove per-user tools and models the build installed (uv, make, Python, .NET 10, Ollama models
  ~7 GB, LiveKit server, ~1.3 GB voice models, local PostgreSQL) if policy requires.

## 9. External keys and accounts for production

Put these in `.env` (names only, from `.env.example`). Empty means keyless mode with a local substitute or fake.

| Provider / account | Env vars | Used by | Local substitute today |
| --- | --- | --- | --- |
| OpenAI | `OPENAI_API_KEY` | Worker LLM, evals, embeddings (`openai/<model>`) | Ollama |
| Google | `GOOGLE_API_KEY` | Worker LLM | Ollama |
| Anthropic | `ANTHROPIC_API_KEY` | Worker LLM | Ollama |
| Azure OpenAI | `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_API_KEY` | Worker LLM | Ollama |
| Any OpenAI-compatible endpoint | `LLM_OPENAI_BASE_URL`, `LLM_OPENAI_API_KEY` | Worker LLM `compat/<model>` | Ollama |
| Model choice | `LLM_FAST_MODEL`, `LLM_STRONG_MODEL`, `LLM_CLASSIFIER_MODEL`, `LLM_FALLBACK_MODELS`, `EMBEDDING_MODEL`, `EMBEDDING_DIM` | Worker, Core.Api, Ingestion, PostProcessing | Ollama models |
| Sarvam AI | `SARVAM_API_KEY` (+ `DOC_PARSER_PROVIDER`, `STT_PROVIDER=sarvam`, `TTS_PROVIDER=sarvam`) | Doc parsing, embeddings, LLM, STT, TTS | local parsers, Vosk/faster-whisper, Piper |
| Speech vendor (STT/TTS) | `STT_PROVIDER`, `STT_API_KEY`, `TTS_PROVIDER`, `TTS_API_KEY` | Worker voice | faster-whisper / Vosk, Piper / Kokoro |
| Recall.ai | `RECALL_API_KEY`, `RECALL_REGION`, `RECALL_WEBHOOK_SECRET` | Meetings | Fake meeting transport |
| HubSpot | `HUBSPOT_CLIENT_ID`, `HUBSPOT_CLIENT_SECRET`, `CRM_CONNECTORS=live` | Integrations | Fake CRM |
| Salesforce | `SALESFORCE_CLIENT_ID`, `SALESFORCE_CLIENT_SECRET`, `SALESFORCE_LOGIN_URL` | Integrations | Fake CRM |
| Zoho | `ZOHO_CLIENT_ID`, `ZOHO_CLIENT_SECRET`, `ZOHO_ACCOUNTS_URL` | Integrations | Fake CRM |
| Freshsales | API key per tenant (custom fields needed, HUMAN-TODO 46) | Integrations | Fake CRM |
| Slack | `SLACK_SIGNING_SECRET`, `SLACK_BOT_TOKEN` | Meetings slash command | Command answers 503 |
| Google Calendar | `GOOGLE_OAUTH_CLIENT_ID`, `GOOGLE_OAUTH_CLIENT_SECRET` | Meetings calendar | Not offered |
| Microsoft Calendar | `MICROSOFT_OAUTH_CLIENT_ID`, `MICROSOFT_OAUTH_CLIENT_SECRET`, `MICROSOFT_OAUTH_TENANT` | Meetings calendar | Not offered |
| SMTP | `SMTP_URL`, `SMTP_FROM` | Briefs, usage alerts | Mailpit |
| Pager / status page | files in `run/secrets/alertmanager/` | Alertmanager | none |
| CAPTCHA provider | adapter for `ICaptchaVerifier` not built yet | Core.Api, widget | Fake verifier |
| Cloud secrets | `SECRET_STORE_KIND` (`azure_kv` or `aws_sm`) | All services | File store |
| CI secrets | repo secret `OPENAI_API_KEY`; vars `EVAL_LLM_FAST_MODEL`, `EVAL_LLM_STRONG_MODEL`, `EVAL_BUYER_MODEL` | Nightly evals | none |

Internal secrets (JWT keys, database and queue passwords, LiveKit keys, webhook secrets) are generated by
`infra/scripts/gen_dev_secrets.py` and are not listed here.

## 10. Costs

| Item | Status |
| --- | --- |
| Paid services used during the build | **Sarvam AI only**, with the user's own key, for the control-plane live smoke tests. Exact credits used were not recorded in the repo. Worker Sarvam live tests were not run in the merge. |
| Sarvam price assumptions | Document AI about ₹0.50 per page; caps `SARVAM_DOC_MAX_PAGES_PER_FILE`=100 and `SARVAM_DOC_MONTHLY_PAGE_CAP`=1000 pages per tenant per month (ADR 0037). LLM prices in `prices.yaml` converted at an assumed 1 USD = 85 INR (ADR 0036). |
| Paid services needed for production | An LLM vendor, streaming STT and TTS (or Sarvam), Recall.ai, CRM developer apps (free sandboxes), a pager and status page, a CAPTCHA provider, cloud hosting (Kubernetes with KEDA, PostgreSQL, Redis, RabbitMQ or Service Bus, object storage, LiveKit). |
| Cost per demo session | Not measured. Needs real providers (HUMAN-TODO 6, 13, 23). |

_To fill in: actual Sarvam usage from the Sarvam dashboard, and the session cost once real providers run._

## 11. Risks and recommended next steps

### Risks
| Risk | Why it matters |
| --- | --- |
| Nothing ran under Docker or WebRTC | Compose, Testcontainers, RabbitMQ and in-room paths may hide wiring bugs |
| Local models are weak | 5/10 browser tasks and 0/3 real tasks; quality with real models is unknown |
| Voice latency unknown | Local answer p50 10.8 s; the 1.2 s target can only be judged with real providers |
| Meeting relay not built | Meeting mode runs only on fakes (B-015) |
| Sarvam data policy unchecked | Customer data must not go to Sarvam until reviewed (HUMAN-TODO 42) |
| Sarvam API shapes assumed | Worker STT/TTS adapters may break on first live call (HUMAN-TODO 43) |
| Pages tested on stubbed API | Admin console may not match the real Core.Api (B-018) |
| No pen test; red-team set unrun | Security claims are unproven (B-009) |
| Several follow-up branches unmerged | Retention, egress, audit and CAPTCHA are not on `main` yet |

### Recommended next steps
1. Merge the pending follow-up branches and task 0.10; refresh sections 2, 4 and 7.
2. Stand up the Linux VM with Docker (HUMAN-TODO 1); run `make up`, `make test-integration` and the in-room checks.
3. Add one real LLM key and one speech provider; re-run bake-off, voice spike and `make eval SUITE=nightly`.
4. Make the owner decisions in section 8.
5. Build the meeting relay, then run the live meeting tests.
6. Onboard one internal tenant end to end, then the three pilots; book a pen test.

## 12. How to run it locally

Without Docker (what this build used, Windows with Git Bash):

```bash
# PATH: add the uv and make winget package dirs and %USERPROFILE%\.dotnet10; set DOTNET_ROOT to it (PROGRESS.md "Environment")
python infra/scripts/gen_dev_secrets.py           # writes .env and run/secrets/dev-vault.json (gitignored)
make help                                         # list targets
make lint
make test                                         # unit tests for every app; no paid providers, no Docker
bash infra/scripts/local-postgres.sh start        # local PostgreSQL 16 + pgvector on 127.0.0.1:5433
make migrate DB_PORT=5433
# DB integration tests need TEST_POSTGRES_ADMIN_CONNECTION pointing at that cluster
make eval SUITE=smoke PROVIDERS=fake
make eval SUITE=meetings PROVIDERS=fake
node apps/fixture-app/src/main.ts                 # fixture target app
```

With Docker (intended setup, unverified here):

```bash
python3 infra/scripts/gen_dev_secrets.py
make up                                           # compose stack, migrate, seed
make test-integration                             # Testcontainers: Postgres, Redis, RabbitMQ
make eval SUITE=nightly PROVIDERS=live            # needs LIVE_TESTS=1 and a provider key
```

Notes:
- Core.Api needs `DEPLOYMENT_ENVIRONMENT=local`, `dev` or `test` to use the file secret store.
- `make openapi` regenerates `packages/contracts/schemas/api/openapi.json`; CI fails on drift.
- Admin console sign-in under compose needs the issuer fix in HUMAN-TODO 29.

---

## Pending at time of writing

> **Update this section as branches merge.** When an item merges, move it into section 2 with its merge commit,
> refresh section 4 counts from `PROGRESS.md`, and close the matching blockers in section 7.

| Item | Branch | Addresses | State on 2026-12-22 |
| --- | --- | --- | --- |
| Hardening: ingest sweeper and regex limits | `phase3/task-fu-ingest-sweeper-regex` | B-006, B-007 | Not merged |
| Object store and retention | `phase3/task-fu-objectstore-retention` | B-009 (retention), B-011 (visitor artefacts), HUMAN-TODO 26/32 object-store gap | Not merged |
| Audit and CAPTCHA | `phase3/task-fu-audit-captcha` | B-009 (audit log, CAPTCHA UI) | Not merged |
| Egress proxy | `phase3/task-fu-egress-proxy` | B-009 (egress allowlist), security review MEDIUM 1-4 (ADR 0044) | Not merged |
| Explorer hand-off | `phase3/task-fu-explorer-handoff` | B-010 (ADR 0043) | Not merged |
| Review fixes | `phase3/task-fu-review-fixes` | Review findings | Not merged |
| TenantAccess cache fix | `phase3/task-fu-tenant-access-cache` | Tenant status read per request (ADR 0041) | Not merged |
| Task 0.10: Phase 0 demo recording and report | `phase0/task-0.10-demo` | `docs/spikes/demo.mp4`, `docs/spikes/phase-0-report.md`, ADR 0010 | Not merged |

Also still to do after those merge:
- Record test counts after the tenant-admin merge (`f992fa8`) and each later merge in `PROGRESS.md`, then copy
  them into section 4.
- Set `STATUS` in `PROGRESS.md` and remove the DRAFT banner at the top of this file.
