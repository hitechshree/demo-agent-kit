# Blockers

## B-001 No Docker on the build machine
- Seen: 2026-12-15, task 0.1.
- `docker` is not installed; Docker Desktop needs admin rights, which the build does not have and must not obtain
  (no sudo / elevation).
- Impact: `make up`, Testcontainers integration tests, Ollama/LiveKit/Postgres-backed spikes cannot run here.
- Workaround: write compose files, migrations and integration tests; validate statically; run unit tests with fakes;
  mark container-dependent "done when" checks as unverified. Resolve with HUMAN-TODO.md items 1 or 4.

## B-002 Some container image tags could not be verified
- Seen: 2026-12-15, task 0.3.
- MinIO is no longer on Docker Hub; quay.io and ghcr.io tag listings need auth. Pinned but unverified:
  `quay.io/minio/minio:RELEASE.2025-04-22T22-12-26Z`, `quay.io/minio/mc:RELEASE.2025-04-16T18-13-26Z`,
  `ghcr.io/soluto/oidc-server-mock:0.8.6`, `ghcr.io/astral-sh/uv:0.13.15`.
- Tried: Docker Hub API (404 for minio), quay.io API and ghcr.io tags list (401).
- Next: on a machine with Docker, `docker pull` each; replace any that fail (ADR 0007).

## B-003 WebRTC to a local LiveKit server is blocked on this laptop
- Seen: 2026-12-15, task 0.6.
- Windows Firewall is on for the active (Public) network profile and blocks inbound UDP. A WebRTC client and a
  natively run `livekit-server` 1.14.0 on the same machine could not complete ICE, neither on 127.0.0.1 (clients
  offer no loopback candidates) nor on the LAN address. Changing the firewall is the machine owner's decision.
- Impact: the in-room voice test (test bot playing WAVs into a room, `apps/widget/dev/voice-test.html`) cannot
  run here.
- Workaround: the same `AgentSession` is measured in-process with a paced microphone and speaker
  (`voice/loopback.py`, ADR 0002 decision 8). WebRTC transport time is not in those numbers.
- Next: HUMAN-TODO.md item 10.

## B-004 Barge-in target conflicts with the turn-taking settings
- Seen: 2026-12-15, task 0.6.
- prompts/phase-0-spikes.md task 0.6 asks that agent audio "stops within 300 ms of buyer speech", while
  docs/build/04-worker.md section 10 sets `min_interruption_duration` 0.5 s (plus at least 1 word): by
  design the agent keeps talking for at least 500 ms of buyer speech, so 300 ms from speech start cannot be met.
- Decision: follow section 10 (it avoids cutting off on coughs and "mm-hm"). docs/spikes/voice.md reports both
  "speech start -> audio stopped" and that time minus the 0.5 s gate. A human should confirm which target is meant.

## B-005 Widget bundle is over the spec size budget (open, needs a decision)
- Seen: 2026-12-15, task 1.10.
- The widget app including livekit-client is 154.9 KB gzipped; 06-frontend.md 1.2 sets 150 KB. livekit-client 2.26.3
  alone is about 148 KB gzipped. The loader (2.3 KB) is well under its 15 KB budget, and the LiveKit chunk loads only
  after the visitor presses Start.
- Current state: `npm run size` (in `make lint` and CI) warns above 150 KB and fails above 160 KB (ADR 0018).
- Next: the owner chooses between accepting 160 KB and requiring a lighter transport (HUMAN-TODO.md item 27).

## B-006 Knowledge sources stuck in `ingesting` are never retried (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 1.8 merge.
- If the ingestion service dies mid-job, the source stays `ingesting`; `POST /v1/knowledge-sources/{id}/ingest`
  refuses it with 409, so only a redelivered queue message can finish it.
- Not fixed in the merge batch: a sweeper needs a new `ingesting_since` column (migration), a cross-tenant sweep and a
  re-enqueue path, which is more than a small integration fix.
- Next: follow-up task: add the column, a periodic sweeper in DemoAgent.Ingestion that resets sources stuck longer
  than a timeout to `pending` (or `error`) and re-enqueues them, with tests.

## B-007 Worker guardrail `name_regex` has no ReDoS protection (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 1.9 merge.
- Product maps can carry guardrail `name_regex` patterns that the worker evaluates with Python `re`, which has no
  timeout; a catastrophic pattern from an imported map could stall a session.
- Next: follow-up task: validate patterns at import (length, nested quantifiers) and/or evaluate them with a
  timeout-capable engine (e.g. `regex` with `timeout=`) or a linear-time engine.

## B-008 Workers deployed as KEDA ScaledJob instead of a Deployment (open, needs a decision)
- Seen: 2026-12-16, task 3.6 merge.
- The Helm chart runs the worker pool as a KEDA ScaledJob (one pod per session, exits after the session, matching
  hard rule 6); the spec says Deployment. `values-dev.yaml` renders a Deployment instead (ADR 0028).
- Next: the owner accepts ScaledJob (needs KEDA in every cluster) or asks for a Deployment-based pool.

## B-009 Security hardening follow-ups (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 3.6 merge.
- Not built: egress allowlist writer (Redis) and the worker launching Chromium via the egress proxy; retention for
  event partitions, orphan screenshots, meeting URLs, orphan visitors and meeting tables; admin SSO, RBAC audit,
  config-change audit log, PII redaction toggle; widget CAPTCHA UI; red_team.yaml is unrun until the runner gate
  includes `red_team`.

## B-010 Explorer follow-ups (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 3.1 merge.
- Resolved 2026-12-22 (merge batch 16, ADR 0043): Orchestrator hand-off of explore jobs, worker progress -> recorder and
  explorer screenshots in the object store are built. Still open: explorer alerts not routed through Integrations.
- Resolved 2026-12-22: `apps/worker/tests/unit/test_screencast.py::test_cdp_screencast_acks_keeps_newest_and_decodes`
  now waits on conditions instead of fixed short timeouts; the skip was removed and it passed in the full batch-16 run.
  (Earlier: failed 3 times in the batch-3 run because `cast.undecodable` stayed 0 within a 2 s poll.)

## B-011 Pilot readiness gaps (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 3.7 merge.
- No tenant/user creation API (ops role + IdP claims); test-login and playbook test endpoints return 503;
  `login_url_globs`/`home_marker` settable only via map import; `totp_secret` unused by the worker; deleting a visitor
  leaves object-store artefacts (manual runbook step); `STAGE_TOKEN_SIGNING_KEY`, `DATA_PROTECTION_KEY`,
  `WEBHOOK_SIGNING_SECRET` unused; status-page relay not built (3.3).

## B-012 Meeting brief follow-ups (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 2.6 merge.
- The worker must write `meetings.participants` and send `participant_id`/`duration_ms` in `utterance.final` (2.3);
  Meetings' publish of a state change has no retry; the transcript sent to the brief LLM is unmasked (the stored brief
  is masked). Also from 1.9: worker `session/context.py` should use `map.app_summary`/`sample_data` (now served
  together with 1.6's full playbooks).

## B-013 Slides and voice follow-ups (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, tasks 2.4 and 1.7 merge.
- 2.4: wire PresentSlides into meeting dispatch and open with slides at join (2.3); admin console deck upload UI not
  built (PersonaRequest.meeting_slides is optional in the console and its persona form never sends it, so a console
  save clears it); infra changes to review: Dockerfile `INSTALL_LIBREOFFICE` arg, compose ingestion `objectdata` volume
  now read-write.
- 1.7: keep the Sarvam registry entries in `session/live_factory.py` when merging the Sarvam work;
  `test_abuse_gets_one_warning...` is slow (~10.8 s of waits against a 10 s limit) and may flake on a loaded machine.
- Machine note: under load, admin-console unit tests with coverage hit the 5 s test timeout in 3 specs (sessions list,
  knowledge, personas full-page flows) in several runs; since a72ff9c those 3 specs have a 15 s timeout. If they still
  flake, look at what makes those flows slow under coverage.
  2026-12-18 (batch 9): `send-bot-form.spec.ts` ("needs an app choice ...") timed out once the same way and passed on
  rerun.
  2026-12-22 (batch 15): Playwright `e2e/map-designer.spec.ts` showed "1 change(s) vs published" instead of 2 once
  (blur not yet applied when checked) and passed on rerun.

## B-014 Ops role reachable only from the widget-key resolver (open, follow-up from the security review)
- Seen: 2026-12-16, read-only security review of main c51f0c9 (MEDIUM 5).
- The ops role used for the `tenants.widget_key` lookup must be reachable only from the widget-key resolver, with its
  own connection string not shared with the app role.
- Next: verify in the deployment config / Helm secrets (HUMAN-TODO.md item 41); add a test or config check if the
  connection strings can be confused. The other review findings (MEDIUM 1-4) went to fu-egress (ADR 0044) and
  fu-explorer (ADR 0043).

## B-015 Meeting mode follow-ups (open, code follow-up, not a human blocker)
- Seen: 2026-12-16, task 2.3 merge.
- The meeting relay between Recall and the worker is not built, so meeting mode only runs against fakes and replays.
- Persona aliases and tenant-user emails are not in the worker session context. Per-language disclosure texts:
  partly resolved by task 3.4 (2026-12-20), which passes the per-language disclosure to meeting mode.
- Zoom is not re-applied after browser-crash recovery (BrowserWatch reload).
- Grafana dashboard 5 (meetings, task 2.7) and the meeting alerts were not tried under docker compose (no Docker here);
  promtool/amtool are not installed locally, so the rules were only parsed by the repo tests.
- Next: build the relay; extend the Core.Api worker context and the worker models; re-apply zoom in recovery, with tests.

## B-016 Meeting entry point test gaps (open, code follow-up, not a human blocker)
- Seen: 2026-12-17, task 2.5 merge.
- No Playwright e2e test for the admin console Meetings page (unit tests only).
- `CalendarPollJob`, `CalendarPoller` and `RedisVisitorDailyQuota` glue code has no tests.
- Next: add an e2e for the Meetings page (IdP/API faked like the other pages) and unit/integration tests for the
  poller job and the Redis quota (fakeredis).

## B-017 Integrations follow-ups (open, needs a decision / code follow-up)
- Seen: 2026-12-18, task 3.3 merge.
- No admin console UI for integrations, webhooks or the delivery log (the task brief lists a delivery-log UI);
  HUMAN-TODO.md item 46 asks for the decision.
- ADR 0026 open questions: `meeting.bot_state` webhooks need `tenant_id` on `MeetingBotStateChanged` (2.6 added
  `tenant_id` to that message; check whether the webhook path can now use it); should CRM deliveries be manually
  retriable from the console; ship a Salesforce permission set via the Metadata API?

## B-018 Admin console pieces not built in task 3.2 (open, code follow-up, not a human blocker)
- Seen: 2026-12-19, task 3.2 merge.
- Not built: link revoke (needs a migration), Integrations and Webhooks screens (see B-017), playbook recorder,
  test console, live session thumbnails, Analytics.
- The new pages were tested only against a stubbed API (unit tests and Playwright e2e with the API faked); no run
  against a real Core.Api yet (HUMAN-TODO.md item 29 covers the compose run).

## B-019 Language support gaps after task 3.4 (open, code follow-up, not a human blocker)
- Seen: 2026-12-20, task 3.4 merge.
- The voice pipeline speaks only English and Hindi (local models); the other 24 languages need a cloud TTS/STT
  provider (HUMAN-TODO.md item 48).
- The per-language Sarvam speaker is not wired into TTS voice selection.
- Closing, idle and meeting fixed replies are still English in 24 languages.
- Indic tokenising splits words at vowel signs (affects matching of phrases and claims).

## B-020 Flaky worker voice integration test under load (open, test follow-up, not a human blocker)
- Seen: 2026-12-22, merge batch 14 (tenant/user admin API).
- `apps/worker/tests/integration/test_live_voice.py::test_voice_turn_runs_the_loop_with_a_tool_then_barge_in_cuts_it`
  failed once in a full worker integration run that took 16 minutes (normally about 2): first audio came 3.000 s after
  end of speech against a `< 3.0` s limit. It passed when run alone. The test (task 1.7) and the voice code were not
  changed by the merge.
- Next: if it flakes again, measure the latency from a monotonic baseline closer to the turn start or give the limit
  headroom on slow machines; keep the 3 s target in the production metric.

## B-021 Flaky C# unit tests seen in merge batches 15-21 (open, test follow-up, not a human blocker)
- Seen: 2026-12-22.
- `DemoAgent.UnitTests.Slides.DeckRenderJobTests.Missing_upload_and_timeout_fail_with_a_message` (task 2.4) failed in 2
  of 4 full unit runs after batch 17 and passed every time alone: with `JobTimeout = TimeSpan.Zero`,
  `CancelAfter(0)` may fire after the fake render has already finished, so no timeout error is recorded. Not caused
  by a merge. Next: make the fake render wait on the token (or cancel the source before rendering) so the timeout
  path is deterministic.
- Batch 19 (2026-12-23): `HttpResourceFetcherTests.Refuses_what_breaks_the_rules(path: "/away")` failed once in a
  full unit run on a loaded machine (passed in batches 15-18); admin console `meetings.page.spec.ts` and
  `onboarding.page.spec.ts` timed out at 5 s under load and pass alone. Next: give them the 15 s SLOW_UI_TEST_MS
  like a72ff9c, and check the '/away' case on a quiet machine.

## B-022 Egress proxy security review findings (open, code follow-up, not a human blocker)
- Seen: 2026-12-23, after the batch 20 merge (security review of ADR 0044 code).
- HIGH: Chromium can bypass the proxy for loopback, WebRTC and QUIC traffic (proxy settings do not cover them).
- HIGH: narrowing an app allowlist is not guaranteed to reach live sessions (the narrower list may not replace the
  wider one).
- Next: fixes are on their own branches (task-fix-egress-bypass, task-fix-egress-revocation, task-fix-blocked-cidrs);
  close this entry when they are merged and verified.
