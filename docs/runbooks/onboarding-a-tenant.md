# Runbook: onboarding a tenant

**Goal:** a pilot tenant can start a widget or share-link demo of their target app within one working day of our
team's time (Phase 3 exit criterion). **Owner:** solutions engineer, with an operator who has database access.
**Applies to:** the code on `main` as of task 3.7. Steps that need a feature that is not built yet say
"(not built yet: task X)" and give today's workaround.

All API calls go through the Gateway (`PUBLIC_BASE_URL`, e.g. `https://api.<domain>`) with an admin-console access
token whose `tenant_id` and `role` claims belong to the new tenant (03-api.md section 1). `tenant_id` never goes in a
body or query string (hard rule 7): the token decides the tenant.

## 0. Before you start (collect from the tenant)
| Item | Why | Where it goes |
| --- | --- | --- |
| Company name, slug (`^[a-z0-9-]{3,40}$`), plan, region (`in`/`eu`/`us`) | tenant row; region pins data and workers | `core.tenants` |
| Website origins that will embed the widget (exact `https://host[:port]`) | widget Origin check | `core.tenants.allowed_widget_origins` |
| Admin users (email, role `owner`/`admin`/`editor`/`viewer`) | console access | identity provider |
| Target app sandbox URL (public https in staging/prod) and URL allowlist globs | navigation guardrail (hard rule 3) | `POST /v1/apps` |
| A dedicated demo **test account** (never a real user) and whether it uses SSO or TOTP | login at session start | `PUT /v1/apps/{id}/credentials` |
| How to reset the sandbox between demos (HTTP hook URL, or none) | clean state each session | `reset_method`, `reset_hook_url` |
| Things the agent must never do (delete, billing, send email...) | forbidden rules (hard rule 2) | `/v1/apps/{id}/forbidden-rules` |
| Product docs / pricing pages the agent may quote | hard rule 8: claims need a retrieved chunk | `/v1/knowledge-sources` |
| Persona: name, title, voice, languages, qualification questions | how the agent introduces itself | `POST /v1/personas` |
| Where briefs go (email recipients, Slack incoming webhook) | sales follow-up | see step 8 |

Start the clock for "time to live" when you receive this list (the wizard tracker is not built yet: task 3.2;
record start and finish times in the pilot tracker meanwhile).

## 1. Create the tenant (ops API, ADR 0041)
An operator whose IdP token carries the separate claim `ops_role=ops` (never granted through the tenant `role`
claim) creates the tenant and invites its first owner in one call:

```http
POST /v1/ops/tenants   (ops_role=ops)
{ "name": "Acme Inc", "slug": "acme", "plan": "growth", "region": "eu", "monthly_minutes_allowance": 1000,
  "hard_stop_at_allowance": false, "allowed_widget_origins": ["https://www.acme.com"],
  "owner_email": "it-lead@acme.com", "owner_display_name": "Ira Lead" }
```
- Response `201 { tenant: {id, ..., widget_key, status}, owner_user_id, invitation_email_sent }`. The tenant id is the
  `tenant.id`; `widget_key` (`pk_live_...`, publishable, not secret) goes into the embed snippet.
- Every ops write is audit-logged in the new tenant (`tenant.created`, `user.invited`; `after.ops_subject` names the
  operator). Plan changes: `PUT /v1/ops/tenants/{tenantId}/plan {plan, monthly_minutes_allowance?,
  hard_stop_at_allowance?}`; read: `GET /v1/ops/tenants/{tenantId}`. The tenant is only ever the path parameter
  (hard rule 7).
- Suspend (all admin calls and new sessions answer 403 "The tenant is suspended."; live sessions finish):
  `POST /v1/ops/tenants/{tenantId}/suspend {"reason": "..."}`; undo with `POST .../reactivate`. Other replicas
  notice within 30 s (membership cache).
- `monthly_minutes_allowance` may be omitted or null: the plan's monthly minutes (starter 300, growth 1500,
  enterprise 10000, internal 1000, overridable per deployment with `PLAN_MINUTES_ALLOWANCE`); set a number only for a
  tenant-specific deal (ADR 0027). The tenant's owner switches `hard_stop_at_allowance` in the console under Usage &
  billing.
- Defaults not settable through the API (retention, recording switches): `data_retention_days` 90,
  `recording_enabled` true, `meeting_recording_enabled` false (the owner edits recording switches; retention still
  needs `demoagent_ops` SQL, reviewed by a second person).
- Plan concurrency: built-in limits starter 2, growth 5, enterprise 20, internal 5; override per deployment with
  `PLAN_CONCURRENT_SESSIONS` (ADR 0013). `VISITOR_CONCURRENT_SESSIONS` (3) caps open sessions per visitor email.

## 2. Users: invite through the API, sign in through the IdP
Core.Api trusts only the validated token (`tenant_id`, `role`, `sub`, `email` claims). There are no IdP API calls
(ADR 0041): each user still needs an IdP account with claims `tenant_id=<tenant-uuid>`, `role=<role>`,
`email=<email>` (locally: the fake IdP's users in `infra/docker-compose.yml`, service `fake-idp`; per-tenant SSO is
task 3.6). What the API adds:
- The owner invites colleagues: `POST /v1/users/invitations {email, display_name, role}` (owner) creates a pending
  user and sends the invitation email (`SMTP_URL`; Mailpit locally on :8025; `email_sent: false` when email is off).
- At first sign-in the console calls `GET /v1/users/me`; it binds the pending row to the token's `sub` (matched on
  the `email` claim). From then on the row is authoritative: `PUT /v1/users/{id}/role` caps the token's role (a
  demoted user loses rights at once, even with an older token) and `DELETE /v1/users/{id}` refuses the user's tokens
  with 403. Keep the IdP's `role` claim in step anyway. The tenant always keeps one owner (409 otherwise).
- `GET /v1/users` (admin) lists the users. Keep at least one `owner` (visitor data export is owner-only) and one
  `admin` (credentials, publishing, forbidden rules, visitor deletion).

Check: the owner signs in to the admin console (`ADMIN_CONSOLE_URL`); `GET /v1/users/me` shows `status: active`;
`GET /v1/apps` returns `[]` (not 401/403).

## 3. Register the target app
```http
POST /v1/apps                      (admin)
{ "name": "Acme CRM sandbox", "base_url": "https://sandbox.acme.com",
  "url_allowlist": ["https://sandbox.acme.com/**"], "login_method": "password",
  "reset_method": "http_hook", "reset_hook_url": "https://sandbox.acme.com/__demo_reset",
  "zoom_percent": 100, "viewport_width": 1280, "viewport_height": 800 }
```
- Outside local/dev/test `base_url`, allowlist globs and `reset_hook_url` must be public https (`UrlPolicy`); a target
  app reachable only on a private network is an open question (HUMAN-TODO item 18).
- `login_method`: `password`, `sso_okta`, `sso_azure_ad`, `sso_google`, `none`. The worker today logs in only with a
  username/password form (`browser/login.py`); SSO login-script replay is not built yet (task 1.9 recorded login
  scripts). For an SSO tenant, ask for a password test account on the sandbox, or stop here.
- The response's `id` is the `app_id`. The secret ref is fixed: `tenant/<tenant_id>/app/<app_id>/login`.
- Login detection hints: send `login_url_globs` (e.g. `["https://sandbox.acme.com/login**"]`) and `home_marker`
  (e.g. `"Dashboard"`) in `POST`/`PUT /v1/apps/{id}` (admin, ADR 0041). They are stored on the app and win over the
  published map's hints field by field; `GET /v1/apps/{id}` shows them. Without any, the worker treats any visible
  password field as the login page and skips the home-page check.

## 4. Store the test-account credentials
```http
PUT /v1/apps/{app_id}/credentials   (admin)
{ "username": "demo@acme.com", "password": "<from the tenant, over a secure channel>", "totp_secret": null }
```
- Stored through `ISecretStore` (`SetAsync`), never echoed; audit entry `app.credentials.set`. `GET /v1/apps/{id}`
  shows `has_credentials: true`.
- Never paste the password into tickets, chat or logs (hard rules 4 and 12). Ask the tenant to type it into the
  console form themselves when possible.
- TOTP: if the test account has an authenticator step, send the base32 `totp_secret` with the credentials, or set,
  rotate or clear it alone with `PUT /v1/apps/{app_id}/credentials/totp {"totp_secret": "..."|null}` (admin; 409
  before credentials exist). It is stored only in the secret store; `GET /v1/apps/{id}` shows `has_totp`. The worker
  fills a one-time-code field (`autocomplete=one-time-code`, or a textbox named like "code"/"OTP") after the
  password step (ADR 0041). SMS/e-mail codes and push approvals are not supported: ask for a TOTP or password-only
  test account.
- Staging/prod: Core.Api refuses the file secret store outside local/dev/test; a vault adapter
  (`SECRET_STORE_KIND=azure_kv|aws_sm`) is required (HUMAN-TODO item 19; not built yet: task 3.6).

## 5. Check the login
`POST /v1/apps/{app_id}/test-login` (admin) queues a short login check in a ready worker (ADR 0041) and answers
`202 {job_id, kind, status}` with `Location: /v1/jobs/{job_id}`. Poll `GET /v1/jobs/{job_id}` until `status` is
`succeeded` or `failed`; `result.report` is `{ok, message}` and `error` repeats a failure message (e.g. "Login
failed: home page marker not found after login"; meanings in [login-failed.md](login-failed.md)). No screenshot is
returned yet. 503 `no_capacity` (Retry-After 5) means no ready worker, or no Orchestrator/broker; a job without a
result after 5 minutes becomes `failed` ("No worker reported a result in time."). Until the worker's assignment loop
routes `RunTestJob` messages (ADR 0041 follow-up), jobs end that way: then finish steps 6-7, start one widget or link
session yourself (step 9) and watch for `LOGIN_FAILED`.

## 6. Product map, forbidden rules, playbooks
1. Import a map: `POST /v1/apps/{app_id}/maps/import` (editor) with pages, features and talking points (or build it
   by hand with `PUT /v1/apps/{app_id}/maps/{version}`). The explorer that drafts maps automatically is not built
   yet (task 3.1).
2. Forbidden rules (admin): `POST /v1/apps/{app_id}/forbidden-rules` with `kind` `element`, `url` or `request`, e.g.
   `{"kind":"url","pattern":{"glob":"**/settings/billing**"},"reason":"Billing is off limits."}` and
   `{"kind":"request","pattern":{"method":"DELETE","url_glob":"**"},"reason":"No destructive requests."}`.
   Add one per item the tenant listed. Review them with the tenant.
3. Playbooks (optional for a pilot): `POST /v1/apps/{app_id}/playbooks`, then `POST .../{id}/publish` (admin).
   `POST .../{id}/test` (editor) runs the playbook once in a worker like the login check above (202 + job to poll;
   `result.report.failed_step` names the failing step).
4. Publish the map: `POST /v1/apps/{app_id}/maps/{version}/publish` (admin). Publishing fails with 400 when the map
   has no page or a feature/published playbook uses an unknown `page_key` (`MapPublishRules`). Publishing moves the
   app from `draft` to `ready`. Without a published map `POST /v1/sessions` returns 409 `app_not_ready`.

## 7. Persona and knowledge
1. `POST /v1/personas` (admin): `name`, `display_title`, `voice`, `languages` (supported locally: `en`, `hi`; 26
   languages are task 3.4), `qualification_fields`, optional `greeting`, `disclosure_text`, `booking_link`,
   `max_minutes`. Sessions use the tenant's oldest persona (SessionCreateEndpoint), so create one persona per tenant.
   `POST /v1/personas/{id}/preview-voice` answers 503 until task 1.7.
2. `POST /v1/knowledge-sources` (editor) for docs/pricing pages, then `POST /v1/knowledge-sources/{id}/ingest`.
   Ingestion is not wired into Core.Api on `main` yet (503 "Knowledge ingestion is not available yet (task 1.8)").
   Until it is, the agent answers pricing, security, limits, SLA, integration and roadmap questions with the
   "will confirm" line (hard rule 8). Tell the tenant.

## 8. Brief delivery
PostProcessing sends each brief to the tenant's `core.integrations` rows (ADR 0019 decision 9): type `email` with
config `{"to": ["sales@acme.com", ...]}` (max 20) over `SMTP_URL`, and type `slack` whose `secret_ref` points at a
secret `{"webhook_url": "https://hooks.slack.com/..."}` (host must be in `SLACK_WEBHOOK_HOSTS`). The console/API to
create these rows is not built yet (task 3.2 Settings / task 3.3 Integrations); CRM push (HubSpot, Salesforce) is
task 3.3. Until then an operator inserts the rows as the tenant (RLS-safe: `set_config('app.tenant_id', ...)` as in
step 3, `demoagent_app`) and stores the Slack webhook URL in the vault under the `secret_ref`, never in the row.

## 9. Go live and verify
1. Widget: give the tenant the embed snippet of 06-frontend.md section 1.1 with `data-key="<widget_key>"`,
   `data-app="<app_id>"` and, when the script is not served from the API origin, `data-api="<PUBLIC_BASE_URL>"`
   (`apps/widget/src/shared/config.ts`); the page origin must be in `allowed_widget_origins`, otherwise
   403 "This origin may not use the widget key."
2. Share link: `POST /v1/links` (editor) `{ "app_id": "<app_id>", "expires_in_days": 7, "max_uses": 5 }`; the URL
   (`/d/<slug>/<token>`) is shown once.
3. Run one full demo yourself. Then check:
   - `GET /v1/sessions?limit=5`: your session is `completed` (not `failed`).
   - `GET /v1/sessions/{id}/events`: `session.started`, turns and tool results, `session.ended`; no `error` event.
   - Grafana dashboard "Agent reliability": no `LOGIN_FAILED` for the app; "Voice latency": p50 under 1.5 s.
   - A brief arrived where step 8 says.
4. Stop the clock and record the time in the pilot tracker.

## Rollback
Unpublish is not an endpoint: to take a tenant offline quickly, empty its widget origins
(`UPDATE core.tenants SET allowed_widget_origins='{}'`, as in [login-failed.md](login-failed.md) "Pause demos") and
stop sharing its links; deleting a tenant and its data is
not built yet (task 3.6 retention jobs).
