# Runbook: LOGIN_FAILED

**Alert:** `LoginFailures` (warn, `notify_tenant_admins="true"`): more than 3 `LOGIN_FAILED` for one app in 15 min,
`sum by (app_id) (increase(session_errors_total{code="LOGIN_FAILED"}[15m])) > 3` (infra/prometheus/alerts.yml).
Routed to `oncall-warn` (Slack) and to `tenant-admins` (a drop receiver until tenant notifications exist: task 3.3).
A single `LOGIN_FAILED` (a buyer reports "the demo didn't start") uses the same steps.

## What happens today
1. At session start the worker reads the credential (`ISecretStore`, ref `tenant/<tenant_id>/app/<app_id>/login`),
   resets the sandbox, starts Chromium and calls `sign_in` (`apps/worker/demo_agent/browser/login.py`):
   - tries the cached storage state (Redis `storage:<app_id>:<credential_version>`, 6 h TTL); if the page still needs
     a login, forgets the cache entry;
   - opens `base_url`; if the URL matches `login_url_globs` or a password field is visible, fills the first textbox
     named like email/user/login, the first password field, clicks the first button named like
     sign in / log in / login / continue, and waits for `load` (10 s, `LOGIN_TIMEOUT_MS`).
2. `LoginFailedError` is raised when (messages are fixed strings, never credentials):
   | message | meaning |
   | --- | --- |
   | `login form not usable` | a Playwright error: page did not load in 10 s, no matching textbox/password/button, navigation error |
   | `still on the login page after submitting` | URL still matches `login_url_globs`: wrong password, locked account, CAPTCHA, MFA prompt on the same path |
   | `home page marker not found after login` | logged in somewhere, but `home_marker` text is not visible: different landing page, consent/terms/MFA interstitial, changed UI copy |
   The worker logs `login.failed` with only the Playwright exception type for the first case.
3. `lifecycle.py` turns it into `SessionFailedError("LOGIN_FAILED")`: event `error {code: LOGIN_FAILED, stage:
   assigned}`, `session.ended` with `end_reason=worker_error`, `SessionCompleted`; the Orchestrator stores the session
   as `failed`; Core.Api counts `session_errors_total{code="LOGIN_FAILED", app_id}`. The worker leaves the room, so the
   visitor's demo ends before the product appears. The worker container exits (hard rule 6).
4. Related codes from the same step, for triage: `CREDENTIAL_MISSING` (no secret at the ref: credentials never set or
   the dev vault was regenerated), `RESET_FAILED` (reset hook failed before login), `CONTEXT_FAILED`,
   `MEDIA_FAILED` (after login).
5. Mid-session expiry (`with_relogin`) and browser-crash relogin (`recover_browser`) exist in
   `session/recovery.py` but are not wired into the live session yet (not built yet: agent loop wiring after task
   1.6), so a session that loses its login mid-demo shows the login page to the buyer instead of failing.

## Triage (15 minutes)
1. **Scope.** In Grafana "Agent reliability", is it one `app_id` or many?
   - Many apps at once: our side (worker image, Playwright/Chromium, egress, DNS). Check the latest worker deploy
     (`BUILD_SHA` in heartbeats), roll back the worker image, and treat as an incident.
   - One app: continue.
2. **Find the failed sessions** (admin token of the tenant, or the console Sessions page):
   `GET /v1/sessions?from=<15 min ago>&limit=50` -> status `failed`; for one of them
   `GET /v1/sessions/{id}/events` -> the `error` event with `code`. Confirm it is `LOGIN_FAILED`, not
   `CREDENTIAL_MISSING`/`RESET_FAILED`.
3. **Worker logs** (Loki, `service=worker`, by `session_id`): `login.failed reason=<TimeoutError|...>`,
   `login.restore_failed`, `session.start_crashed`. Logs never contain the credential; do not add it.
4. **Credentials present?** `GET /v1/apps/{app_id}` -> `has_credentials: true`. If false (or the error is
   `CREDENTIAL_MISSING`), credentials were never stored or were wiped (local: `gen_dev_secrets.py` rewrites the dev
   vault) -> ask the tenant admin to `PUT /v1/apps/{app_id}/credentials`.
5. **Did anything change on the tenant's side?** Ask the tenant admin (the alert is meant for them too):
   password changed or expired, account locked after failures, MFA/SSO enforced, new consent banner or terms page,
   new login page URL, sandbox down or slow (> 10 s load), IP allowlist that excludes our egress.
6. **Reproduce without the agent** (never with the credential on your screen share): sign in to `base_url` with the
   test account in a private browser window as the tenant admin, or ask them to. If that fails, it is the account.

## Fix by cause
| Cause | Fix |
| --- | --- |
| Password changed / expired / wrong | tenant admin stores the current one with `PUT /v1/apps/{app_id}/credentials` ([rotating-credentials.md](rotating-credentials.md)); the cache key changes with it |
| Account locked | tenant unlocks it and, if possible, disables lockout for the demo account. Pause demos first (below) so retries do not lock it again |
| MFA/TOTP or SSO now required | TOTP: store the base32 secret with `PUT /v1/apps/{id}/credentials/totp` (ADR 0041); the worker enters the code after the password. SMS/push MFA and SSO script replay are not supported (task 1.9 login scripts): ask for a TOTP or password-only test account |
| Login page moved, or a new interstitial | update `login_url_globs` / `home_marker` with `PUT /v1/apps/{id}` (ADR 0041; the app's values win over the map's), then re-run `POST /v1/apps/{id}/test-login` |
| Sandbox slow (> 10 s) or down | tenant fixes the sandbox; `LOGIN_TIMEOUT_MS` is a code constant (10 s), not configurable |
| Our egress blocked | give the tenant the egress IPs of the region (egress proxy: task 3.6) |
| Stale cached state | `redis-cli --scan --pattern 'storage:<app_id>:*' \| xargs redis-cli del` (harmless; next session logs in with the password) |

## Pause demos for one app while you fix it
There is no "disable app" switch (not built yet: task 3.2). Options, least to most disruptive:
- remove the share links' remaining uses (not an endpoint yet) or ask the tenant to hide the widget on their site;
- empty `core.tenants.allowed_widget_origins` for the tenant (affects all its apps; note the old value and restore
  it afterwards). The app role may update that column under RLS:
  `BEGIN; SELECT set_config('app.tenant_id','<tenant-uuid>',true); UPDATE core.tenants SET allowed_widget_origins='{}' WHERE id='<tenant-uuid>'; COMMIT;`

## Verify and close
- One demo by you starts and reaches the home page; `session.started` present, no `error` event.
- `increase(session_errors_total{code="LOGIN_FAILED",app_id="<app_id>"}[15m])` back to 0; the alert resolves.
- Tell the tenant admin what changed and how to avoid it (dedicated demo account, no expiry, no MFA).
