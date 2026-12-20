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

## 1. Create the tenant row (not built yet as an API or wizard: task 3.2)
There is no tenant sign-up endpoint. Tenant rows are created by the `demoagent_ops` role (the app role may not
insert into `core.tenants`, ADR 0011; code path `TenantProvisioner` in `DemoAgent.Core.Api/Data`). Until the
wizard exists, an operator runs this once with `POSTGRES_OPS_CONNECTION` (BYPASSRLS, so it is reviewed by a second
person before running):

```sql
-- id: a fresh UUID v7 (e.g. `python -c "import uuid; print(uuid.uuid7())"` on Python 3.14+, or any v7 generator)
INSERT INTO core.tenants (id, name, slug, plan, region, allowed_widget_origins, widget_key)
VALUES ('<tenant-uuid>', 'Acme Inc', 'acme', 'growth', 'eu',
        ARRAY['https://www.acme.com'], 'pk_live_<32 random alphanumerics>')
ON CONFLICT (id) DO NOTHING;
```
- `widget_key` is the publishable key the widget sends as `X-Widget-Key` (resolved by `WidgetKeyResolver`). It is not
  a secret, but generate it randomly (e.g. `python -c "import secrets,string;print('pk_live_'+''.join(secrets.choice(string.ascii_letters+string.digits) for _ in range(32)))"`).
- Defaults you may change in the same statement: `monthly_minutes_allowance` (NULL = the plan's monthly minutes:
  starter 300, growth 1500, enterprise 10000, internal 1000, overridable per deployment with `PLAN_MINUTES_ALLOWANCE`;
  set a number only for a tenant-specific deal, ADR 0027), `hard_stop_at_allowance` (false; the tenant's owner can
  switch it in the console under Usage & billing), `data_retention_days` (90), `recording_enabled` (true),
  `meeting_recording_enabled` (false).
- Plan concurrency: built-in limits starter 2, growth 5, enterprise 20, internal 5; override per deployment with
  `PLAN_CONCURRENT_SESSIONS` (ADR 0013). `VISITOR_CONCURRENT_SESSIONS` (3) caps open sessions per visitor email.

## 2. Create the tenant's admin users in the identity provider
Core.Api trusts only the validated token: `tenant_id` and `role` claims (Auth/AuthSetup.cs,
`UseTenantFromToken`; a token without `tenant_id` gets 401). Per-tenant SSO (SAML/OIDC) is not built yet (task 3.6),
and there is no users API yet (task 3.2). Today: add each user to our IdP with claims
`tenant_id=<tenant-uuid>`, `role=<owner|admin|editor|viewer>`, `email=<email>`. (Locally the fake IdP's users are
configured in `infra/docker-compose.yml`, service `fake-idp`.) At least one `owner` (visitor data export is owner-only)
and one `admin` (credentials, publishing, forbidden rules, visitor deletion).

Check: sign in to the admin console (`ADMIN_CONSOLE_URL`) as the owner; `GET /v1/apps` returns `[]` (not 401/403).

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
- Login detection hints (`login_url_globs`, `home_marker`) live in `core.target_apps.login_script` and have no API
  yet (not built yet: task 3.2 editor). Without them the worker treats any visible password field as the login page
  and skips the home-page check; for apps whose login page is on another host or path, an operator sets them as
  the tenant (RLS-safe):
  ```sql
  BEGIN; SELECT set_config('app.tenant_id', '<tenant-uuid>', true);
  UPDATE core.target_apps SET login_script = '{"login_url_globs":["https://sandbox.acme.com/login**"],"home_marker":"Dashboard"}'
  WHERE id = '<app-uuid>';
  COMMIT;
  ```
  (run as `demoagent_app`, `POSTGRES_CONNECTION`).

## 4. Store the test-account credentials
```http
PUT /v1/apps/{app_id}/credentials   (admin)
{ "username": "demo@acme.com", "password": "<from the tenant, over a secure channel>", "totp_secret": null }
```
- Stored through `ISecretStore` (`SetAsync`), never echoed; audit entry `app.credentials.set`. `GET /v1/apps/{id}`
  shows `has_credentials: true`.
- Never paste the password into tickets, chat or logs (hard rules 4 and 12). Ask the tenant to type it into the
  console form themselves when possible.
- `totp_secret` is stored but the worker does not use it yet (TOTP login not built yet); do not onboard a test
  account that requires MFA.
- Staging/prod: Core.Api refuses the file secret store outside local/dev/test; a vault adapter
  (`SECRET_STORE_KIND=azure_kv|aws_sm`) is required (HUMAN-TODO item 19; not built yet: task 3.6).

## 5. Check the login
`POST /v1/apps/{app_id}/test-login` should return `{ ok, screenshot_url, message }`, but the worker-less login job
is not built yet: today it answers 503 `no_capacity` "Login testing is not available yet (task 1.5)". Workaround:
finish steps 6-7, start one widget or link session yourself (step 9) and watch for `LOGIN_FAILED`
([login-failed.md](login-failed.md)).

## 6. Product map, forbidden rules, playbooks
1. Import a map: `POST /v1/apps/{app_id}/maps/import` (editor) with pages, features and talking points (or build it
   by hand with `PUT /v1/apps/{app_id}/maps/{version}`). The explorer that drafts maps automatically is not built
   yet (task 3.1).
2. Forbidden rules (admin): `POST /v1/apps/{app_id}/forbidden-rules` with `kind` `element`, `url` or `request`, e.g.
   `{"kind":"url","pattern":{"glob":"**/settings/billing**"},"reason":"Billing is off limits."}` and
   `{"kind":"request","pattern":{"method":"DELETE","url_glob":"**"},"reason":"No destructive requests."}`.
   Add one per item the tenant listed. Review them with the tenant.
3. Playbooks (optional for a pilot): `POST /v1/apps/{app_id}/playbooks`, then `POST .../{id}/publish` (admin).
   `POST .../{id}/test` is not available yet (503, task 1.5).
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
