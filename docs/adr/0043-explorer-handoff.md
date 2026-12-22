# 0043: Explore jobs through the Orchestrator, progress to the job recorder, screenshots in the object store

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
ADR 0031 left the explorer's control-plane path as a documented stub: `PendingExploreDispatcher` logged and left the
job `queued`; an operator ran the CLI and imported the draft by hand. Screenshots were written next to the draft on local
disk, alerts were only logged inside the recorder. The follow-ups: hand explore jobs to a worker through the Orchestrator,
wire the worker's progress to `JobProgressRecorder`, put screenshots in the object store, raise "job finished/failed"
alerts, and fix a flaky screencast test. A security review added: the explorer CLI always used the plaintext file secret
store, and the explorer prompts must wrap screen text in `<untrusted_screen>` (hard rule 5).

## Decisions
1. **Two new contracts** (`packages/contracts/schemas/messages`, additive): `AssignExplore` (Orchestrator -> one explore
   worker: `job_id`, `tenant_id`, `app_id`, `kind`, `worker_token`) and `ExploreJobUpdate` (worker -> Core.Api: `status`
   running/succeeded/failed, `progress`, final `result`, `error`, `draft_map_id`). Examples and round-trip tests on both
   sides.
2. **A separate explore pool.** `MODE=explore` workers register like session workers (heartbeat key `worker:<id>`, TTL
   15 s, set before SADD, ready heartbeat every 5 s) but in `workers:explore:<region>`, so a demo session never lands on
   an explorer. Compose runs them as service `explorer` (`EXPLORE_POOL_SIZE`, default 1). One job per process, then
   exit (hard rule 6, same as sessions). `EXPLORE_JOB_FILE` set = the old one-shot file mode (ADR 0031); empty = pool.
3. **Dispatch.** With `ORCHESTRATOR_URL`, Core.Api's `OrchestratorExploreDispatcher` posts `{job_id, tenant_id, app_id,
   kind, region}` (region from the tenant row) to the Orchestrator's `POST /internal/v1/explore-assignments` (same bearer
   check as `/internal/v1/assignments`). `ExploreAssignmentService` SPOPs an explore worker, polls up to
   `ASSIGN_TIMEOUT_MS`, mints a **job token** and publishes `AssignExplore` to `worker.<id>` (default exchange,
   mandatory, confirmed, 60 s expiry). A worker whose queue is gone is skipped; an unconfirmed publish drops that worker
   (it may hold the job) and answers "none". When a worker took it, Core.Api moves the job `queued -> running` at once
   (ops role) so it is never offered twice. Without `ORCHESTRATOR_URL` (local/dev/test only) the stub stays.
4. **Job token** (`WorkerTokens.ExploreScope`): HS256 with `WORKER_TOKEN_SIGNING_KEY`, issuer/audience as the session
   worker JWT, claims `job_id`, `tenant_id`, `scope=explore`, 150 min. Core.Api accepts it only on
   `/internal/v1/worker/explore-job*` (policy `explore-worker`); it cannot read a session context and a session token
   cannot read a job. Job and tenant come only from the token (hard rule 7); RLS applies.
5. **Worker -> Core.Api over HTTP, not the broker.** `GET /internal/v1/worker/explore-job` returns the job spec (the
   worker's `ExploreJob`: app, login hints, every forbidden rule with `enabled`, the latest published map in the import
   format with only published playbooks, `credential_ref` but never a credential, limits 300 pages / 120 min).
   `POST .../updates` applies an `ExploreJobUpdate` through `JobProgressRecorder` (204, 409 once the job ended, 400 for
   another job's id). `POST .../draft` imports the draft (import format, ADR 0021) as the app's next **draft** map
   version with draft playbooks, once per running explore job, with no forbidden rules, and records `draft_map_id`.
   Chosen over a broker message because the token authenticates each report (the shared broker login does not, ADR 0014
   deferred item) and it is testable without RabbitMQ.
6. **Progress.** The crawler's sink keeps the newest snapshot; a reporter loop posts it every 5 s when it changed and at
   least every 30 s anyway (keepalive). The recorder clamps values and adds `percent` = visited / min(max_pages, visited
   + queued), at most 99 while running and 100 on success. `ExploreDispatchSweeper` (every 30 s; with the
   Orchestrator dispatcher) offers queued jobs older than 30 s again and fails `running` jobs silent for 10 minutes with
   `EXPLORE_WORKER_LOST` (a crashed worker). In both modes (also with the local stub dispatcher, which is never asked
   again) the sweep fails `explore` / `playbook_replay` jobs still `queued` after 60 minutes with `EXPLORE_NO_WORKER`:
   before, such a job stayed queued forever and the one-active-job-per-app index answered 409 to every later explore
   (database review of main f992fa8). The sweep lists only these two kinds; test jobs (ADR 0041) keep their own
   dispatch and 5-minute timeout. Worker failures are reported with a code and the exception type only
   (`CONTEXT_FAILED`, `INVALID_ASSIGNMENT`, `CREDENTIAL_MISSING`, `EXPLORE_FAILED`, `DRAFT_REJECTED`), never page text.
7. **Screenshots** go through the worker's existing object-store path (`ObjectStore.put_bytes`, MinIO or the file store,
   bucket `sessions`) under `tenants/<tenant_id>/explore/<job_id>/screens/<hash>.jpg`; that key is the page's
   `screenshot_ref` in the draft. Core.Api keeps a ref only when it is under the job's own prefix (anything else becomes
   null). The CLI still writes `screens/` locally.
8. **Alerts.** Integrations (task 3.3) is not on main: there is no Slack/email/tenant-admin delivery to call. The recorder
   now tells an `IJobNotifier` once a job reaches a final status (`JobNotice`: ids, kind, status, error code, the
   `map_diff` / `playbook_at_risk` / `playbook_broken` alerts). The only adapter is `LoggingJobNotifier` (structured
   warning logs); tests use a recording fake. A notifier failure is logged and never undoes the recording.
9. **Secret store.** `providers.secrets.build_secret_store(kind, path, environment)` is the one place that picks the
   adapter from `SECRET_STORE_KIND`: only `file` exists in this build; `azure_kv`/`aws_sm` fail loudly; the plaintext file
   store is refused outside local/dev/test (as `PostProcessingSetup` and Core.Api do). The explorer CLI, the explore
   worker and the session worker all use it.
10. **Prompts.** `explorer_page_summary` already wrapped the observation in `<untrusted_screen>`. `explorer_feature_grouping`
    did not: its page summaries carry screen text (titles, element names, URL patterns). v2 wraps `pages_json` in
    `<untrusted_screen>` and says to ignore instructions inside; every field is neutralised first (now also URL pattern
    and role). 05-prompts.md section 6 is updated.
11. **Flaky test** `test_cdp_screencast_acks_keeps_newest_and_decodes`: the first undecodable frame makes Pillow load
    every image plugin (`Image.init`) inside the decode thread. In the full run another test has done that already; run
    alone on this machine it took longer than the test's fixed 2 s poll. The test now waits on the condition itself
    (bounded at 60 s) and gives the next decode the same bound; every assertion is unchanged.

## Consequences
- New Core.Api routes are internal only (the Gateway does not route `/internal`). Core.Api needs `WORKER_TOKEN_SIGNING_KEY`
  for explore workers, as for session workers.
- Retention (ADR 0028) does not delete explore screenshots; they belong to a draft map version, which is kept.
- The explore worker's broker and Redis paths run only against real servers (no Docker here): `RabbitBus.listen_for_explore`
  is covered by the parse tests and the fake bus; the HTTP and database paths are integration-tested against PostgreSQL.
