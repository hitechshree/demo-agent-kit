# 0041: Tenant and user administration, app login hints and TOTP, test-login and playbook-test jobs

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
The pilot-readiness review (task 3.7, ADR 0029, runbooks) left four gaps: tenants were created by hand-written
`demoagent_ops` SQL, there was no users API (roles lived only in IdP claims), login hints and TOTP could not be set
through the API (SQL or map import only; the worker ignored `totp_secret`), and `POST /v1/apps/{id}/test-login` and
`POST .../playbooks/{pid}/test` answered 503.

## Decision
1. **Ops API, separate claim.** `/v1/ops/tenants` (create, get, plan, suspend, reactivate) needs the policy `ops`:
   claim `ops_role=ops`, distinct from the tenant `role` claim so no tenant role ever grants it. Ops tokens still
   carry a home `tenant_id` (the Gateway is unchanged); `/v1/ops/*` skips tenant access rules. The target tenant is
   only the `{tenantId}` path parameter (hard rule 7). SQL runs on the ops data source (BYPASSRLS) inside one
   transaction that also writes `audit_log` rows in the target tenant (`actor_user_id` NULL, operator `sub` in
   `after.ops_subject`). Create generates a `pk_live_` widget key and invites the first owner. Allowances follow ADR 0027: `monthly_minutes_allowance` is the
   tenant's own override, null (the default on create, and when a plan change omits it) means the plan's; responses
   also show `effective_monthly_minutes_allowance`. A plan change keeps `hard_stop_at_allowance` unless given.
2. **Suspension.** `core.tenants.status` (`active|suspended`, migration 0011). A suspended tenant's admin calls and
   new sessions get 403 "The tenant is suspended."; live sessions are not killed. Status is read per request through
   `TenantAccess` (ops data source, 30 s cache, invalidated locally on change), so other replicas follow within 30 s.
3. **Users map to IdP subjects, no IdP calls.** `core.users.status` (`invited|active|removed`). Owners invite (pending
   row + email through `IEmailSender`, moved from PostProcessing to `DemoAgent.Shared.Email`); `GET /v1/users/me`
   binds an invited row to the token's `sub` by the `email` claim. Once bound, the row's role **caps** the token's role
   (min of the two), so demotion is immediate; a removed user (soft remove, row kept for audit) is refused with 403.
   Callers with no bound row keep their token role (IdP-only users, tests, the dev seed). The tenant always keeps
   one owner (row lock, 409).
4. **App login hints and TOTP.** `login_url_globs` and `home_marker` are accepted by `POST/PUT /v1/apps` and stored in
   `target_apps.login_script`; they now win over the published map's hints field by field (previously the map won).
   `PUT /v1/apps/{id}/credentials/totp` sets or clears only the base32 TOTP secret, read-modify-write in
   `ISecretStore` (hard rule 4); responses only show `has_totp`. The worker (`browser/login.py`, `pyotp==2.12.5`)
   enters a code in a one-time-code field after the password step when the credential has `totp_secret`.
5. **Test jobs.** Test-login and playbook-test insert a `core.jobs` row (`kind` `test_login|test_playbook`) and ask the
   Orchestrator (`POST /internal/v1/test-jobs`) to hand a ready worker a new `RunTestJob` message (contract
   `messages/run_test_job.json`) on its `worker.<id>` queue, with a job spec (app settings, hints, credential
   *ref*, forbidden rules, playbook) and a 10-minute job-scoped worker token (`job_id` claim, no `session_id`). The
   worker posts `{ok, message, failed_step}` to `POST /internal/v1/worker/jobs/result` (policy `worker-job`); the
   console polls `GET /v1/jobs/{id}`. No worker, no Orchestrator or an unroutable message: 503 `no_capacity`,
   Retry-After 5, job marked failed. No result within 5 minutes: failed on the next read or start. The
   Orchestrator's internal body cap rose from 16 KB to 64 KB for job specs.

## Consequences
- The worker's queue carries `AssignSession` or `RunTestJob` (`session/bus.py` `parse_worker_message`; both forbid
  extra fields). `session/lifecycle.py` runs a test job through `handle_test_job` (`explore/test_jobs.py`) within
  240 s, then exits like after a session (READY -> ASSIGNED -> LIVE -> ENDING -> EXITED, no `SessionCompleted`). A
  job that arrives while the worker is stopping is reported failed at once. The job opens its own browser through the
  explorer's `browser_session`, not the warmed one.
- Test jobs return no screenshot or recording yet.
- The IdP must issue `ops_role` only to operators, and the `email` claim for invitation binding.
- Removing a user does not revoke IdP sessions; Core.Api refuses the tokens instead.
- Merged with main after tasks 3.2-3.5: the migration is 0011 (`20261218000000_TenantAdmin`, after `_Usage`); its
  down step lifts FORCE RLS on `core.jobs` for the one DELETE of test jobs, like 0010 does.
- Fixed on the way: a duplicate `using` in `CoreApiSetup.cs` on main that broke the build (CS0105).
- Amendment (2026-12-22): the `TenantAccess` cache is bounded at `TenantAccess.MaxEntries` (10,000 tenant/subject
  entries). When full it drops expired entries, then the entries closest to expiry, freeing a tenth of the bound at
  once. An evicted entry is read again from the database, so the 30 s TTL and the invalidation on suspend, reactivate
  and membership changes behave as before. No migration.
