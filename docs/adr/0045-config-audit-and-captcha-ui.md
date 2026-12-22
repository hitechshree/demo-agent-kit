# 0045: Config-change audit log, RBAC audit, widget CAPTCHA step, CSP (follow-up to task 3.6)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16

## Context
ADR 0028 left four security items open: an audit log for all config changes, an RBAC enforcement audit, the widget UI
for the `captcha_required` challenge, and the PII redaction toggle. A later security review added a Content-Security-Policy
for the admin console and CSP guidance for host pages that embed the widget's CAPTCHA step.

## Decisions
1. **One mechanism: an EF Core `SaveChangesInterceptor`** (`Core.Api/Audit/ConfigAuditInterceptor.cs`), not an
   endpoint filter. It sees real before/after values, writes in the same transaction as the change (both commit or
   neither), and covers any future endpoint or entity (users, settings from the parallel tenant-admin task) without
   per-endpoint code. It runs only when the request's user holds an admin role (`viewer`..`owner`); seeding, background
   jobs, workers and anonymous widget/link calls are not admin writes.
2. **What is audited** (`AuditedEntities`): tenant (settings), user, target_app, product_map (pages and features are
   summarised in the map's entry by key: `{"pages": {"added": [...], "removed": [...], "changed": [...]}}`),
   forbidden_rule, playbook, persona, knowledge_source, link, integration. Action `<entity>.created|updated|deleted`;
   `before`/`after` hold only the changed fields (created: all fields in `after`; deleted: all in `before`). `id`,
   `tenant_id`, `created_at`, `updated_at` and runtime fields written by jobs (playbook runs, source status/chunk count,
   link uses, last login, integration status) are left out; an update that touches only those writes nothing.
   Actor = `users.id` matched on the token's `sub` (null if the user row does not exist), `ip_hash` via `IpHasher`.
3. **No secrets in a diff** (`AuditRedactor`): a field or JSON key whose name contains password, secret, token,
   credential, api key, private/access/signing key, widget key, hash, cookie, authorization, passcode, or ends in
   `enc` is stored as `[redacted]` (a change to it is still recorded, without values); URLs lose user info, query and
   fragment; emails and phone numbers are masked (`PiiMask.Text`); strings are cut at 300 chars, arrays and objects at
   50 items, JSON at depth 8. Credentials themselves never reach an entity (they go to `ISecretStore`).
4. **Explicit entries win.** Endpoints that already write a semantic entry (`map.publish`, `forbidden_rule.create`,
   `app.credentials.set`, `privacy.*`, `session.end`, map import) keep it; the interceptor adds no second, generic
   entry for the same entity id in that save. Bulk SQL (`ExecuteUpdate`) bypasses the interceptor, so the one admin
   write that used it without an entry, knowledge `ingest`, now writes `knowledge_source.ingest` explicitly.
5. **Map PUT merges by key** instead of delete-all + insert-all: pages matched by `page_key`, features by `name`,
   updated in place, others added/removed (tracked). The audit can then list what changed, and no insert can collide
   with a row deleted in the same save on the `(map_id, page_key)` / `(map_id, name)` unique keys (the EF model does
   not know them, so EF could otherwise order the insert first). A new draft is still two saves (map row, then
   content), so creation writes `product_map.created` and then `product_map.updated` with the pages.
6. **RBAC audit**: the role table is code. `RbacMatrixTests` (unit) enumerates every mapped endpoint and fails when one
   is missing from the table, has a different policy, or a non-health/OpenAPI/session-start route has no
   authorization. `RbacApiTests` (integration) calls each role-guarded route with every lower role (expects 403) and
   with the minimum role (expects not 401/403/500), random ids and empty bodies so nothing changes. Result: every
   endpoint already matched 03-api.md; no fixes were needed. **There is no `ops` role** in 03-api.md or
   `users.role` (owner/admin/editor/viewer); `Roles.AtLeast("ops")` throws and the test pins that.
7. **CAPTCHA challenge in the 429 body.** `captcha_required` problems now carry
   `"captcha": {"provider": "...", "site_key": "..."}` from `ICaptchaVerifier` (new `Provider`/`SiteKey` members):
   `fake`/`fake-site-key` in local/dev/test, `none` with the fail-closed verifier. Site keys are public. A real
   Turnstile or hCaptcha verifier adapter (and its env vars) is still not built (ADR 0028).
8. **Widget CAPTCHA step** (`apps/widget/src/app/captcha.ts`): on 429 `captcha_required` the widget shows a "One
   quick check" step, renders the provider's challenge, and retries `POST /v1/sessions` with `X-Captcha-Token`. A
   rejected token shows the step again with a notice; provider `none`, an unknown provider or a load/render failure
   end on the error screen; Cancel closes. Providers: `turnstile` and `hcaptcha` (explicit render API from their
   fixed script URLs, never a URL from the API) and `fake` (one button that yields `fake-captcha-pass`, harmless
   against a real verifier). `captcha.ts` is its own lazy chunk imported only on that path, and the provider script is
   added to the host page only then. The connect timeout and the mic are released while the visitor solves it.
9. **Admin console CSP** (`apps/admin-console/nginx.conf`, installed as an nginx template):
   `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self';
   connect-src 'self' ${OIDC_ORIGIN}; media-src 'self' blob: ${CSP_MEDIA_ORIGINS}; form-action 'self' ${OIDC_ORIGIN};
   frame-ancestors 'none'; object-src 'none'; base-uri 'self'`.
   - `style-src 'unsafe-inline'` (styles only): Angular adds component styles, including Angular Material's, as
     runtime `<style>` elements. A per-request nonce (`ngCspNonce` filled by nginx `sub_filter`) would avoid it but adds
     moving parts for little gain: scripts stay strictly `'self'`, so injected markup cannot run code. Revisit with
     Angular's `autoCsp` when it covers styles.
   - Critical-CSS inlining is turned off in the production build (`inlineCritical: false`): it loads the stylesheet
     through an inline `onload` handler, which `script-src 'self'` blocks.
   - `OIDC_ORIGIN` (default `http://localhost:8081`, must equal the authority's origin in `environment.ts`) and
     `CSP_MEDIA_ORIGINS` (origins of signed recording URLs, default empty) come from the container environment;
     `NGINX_ENVSUBST_FILTER` limits substitution to these two so nginx's own `$host`-style variables are untouched.
   - `e2e/serve.mjs` sends the same header (read from nginx.conf), so every admin E2E runs under the policy, and
     `e2e/csp.spec.ts` fails on any CSP violation.
10. **Host-page CSP for the widget CAPTCHA** (documented in apps/widget/README.md): a host page with its own CSP must
    allow the widget script and API origins as before, plus, only if the tenant's CAPTCHA provider is enabled:
    Turnstile `script-src https://challenges.cloudflare.com; frame-src https://challenges.cloudflare.com`; hCaptcha
    `script-src https://js.hcaptcha.com https://*.hcaptcha.com; frame-src https://*.hcaptcha.com; style-src
    https://*.hcaptcha.com; connect-src https://*.hcaptcha.com`. The fake provider needs nothing.

## Not done
- **PII redaction toggle**: spec'd only as a Settings > Security switch (06-frontend.md 3.2) and "emails/phones in
  transcripts before analytics" (phase 3 prompt); no column, API, transcript or analytics pipeline for it exists
  yet, and Settings/tenant endpoints are being built by the parallel tenant-admin task. Needs a `tenants` column
  (migration), the settings API field, and PostProcessing applying `PiiMask.Text` to transcripts when on.
- **Audit log console view**: the read API `GET /v1/audit-log` (admin+) now exists on main (ADR 0033); a console
  screen for it is not part of this branch.
- Real CAPTCHA verifier adapter (server side) and its env vars; until then production fails closed (ADR 0028).

## Merge with main (2026-12-22)
Main gained role-based admin (task 3.2), the tenant admin API (ADR 0041), decks (ADR 0032), integrations and
outbound webhooks (ADR 0026) and editor screens (ADR 0033) after this branch was cut. Reconciled as follows:
- **Audit, explicit entries still win.** The new endpoints write semantic entries through main's
  `RequestContext.AuditAsync` (`tenant.settings.update`, `user.invited|activated|role_changed|removed`,
  `usage.hard_stop_changed`, `app.credentials.totp_set|totp_cleared`, `webhook.*`, `integration.*`,
  `delivery.retried`); the interceptor's rule from decision 4 keeps them and adds no generic duplicate (unit test
  `Tenant_admin_entries_for_settings_and_users_win_over_generic_ones`). Ops endpoints (`/v1/ops/tenants...`) write
  through `TenantAdminStore` with Npgsql in their own transaction and audit every write there (`tenant.created`,
  plan, suspend, reactivate); EF interceptors do not see those writes, so nothing is doubled or lost.
- **Decks are configuration**: `Deck` is added to `AuditedEntities` (`deck.created|deleted`, `title`, `app_id`,
  source key/type); render status, slide count, last error and render time are job output and ignored. Deck slides,
  OAuth states, webhook deliveries and monthly usage are runtime data and stay out. `POST /v1/decks/{id}/render`
  uses `ExecuteUpdate` and writes no entry (it re-runs a job; it changes no configuration).
- **RBAC table** (`RbacMatrixTests`, `RbacApiTests`) now lists every route of main: 32 new tenant-role routes with
  the policies in code, which match 03-api.md where it names a role (users, usage, settings, audit log, leads,
  onboarding, links, TOTP) and ADRs 0026/0032 elsewhere. The 5 `/v1/ops/tenants` routes need `OpsAuth.Policy`
  (`ops_role=ops` claim); the integration test checks that every tenant role, owner included, gets 403 on them.
  `ops` is still not a tenant role (`Roles.AtLeast("ops")` throws). `GET /v1/slides/{token}` is public by design
  (HMAC-signed, expiring URL, ADR 0032) and joins the public allowlist; the worker job result route uses
  `WorkerAuth.JobPolicy`, accepted alongside `WorkerAuth.Policy`.
- **CAPTCHA**: main's task 3.6 check in `SessionCreateEndpoint` is kept as is; this branch only adds the challenge to
  its 429 body. Main's new suspended-tenant 403 runs before it and shows the widget's error screen.
- No migration was needed.

## Consequences
- Every admin save in Core.Api may run one extra query (actor lookup, cached per request) and writes audit rows in
  the same transaction; audit_log stays append-only (trigger + privileges, migration 0001).
- New entity types that are configuration must be added to `AuditedEntities`, and new endpoints to the RBAC table, or
  the unit tests fail (endpoints) / the entity is silently not audited (entities: review item).
