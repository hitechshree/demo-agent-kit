# 0033: Admin console onboarding wizard and editors (task 3.2)

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
Task 3.2 asks for an onboarding wizard with a checklist and a "time to live" tracker, a visual product map editor
(page list, screenshot with element boxes, feature editing, mark never-press), a playbook recorder, a test console
with a reasoning trace, a forbidden-actions tester, and the Leads, Live (thumbnails, silent watch), Links, Analytics,
Settings and Audit log screens of 06-frontend.md 3.2. The console conventions are those of ADR 0020 (hand-written
typed API client, OIDC, Vitest, Playwright E2E against a fake IdP and an in-memory API). Several screens depend on
worker, LiveKit or API features that do not exist yet; the brief says to build UI only where an API exists.

## Decisions
1. **Onboarding status is derived, not stored**: `GET /v1/apps/{id}/onboarding` (viewer+, RLS-scoped) returns six
   steps in order `app`, `credentials`, `map`, `persona`, `knowledge`, `widget`, each `{key, done, done_at, detail}`:
   - credentials: the secret store holds the app's credential (or `login_method = none`); `done_at` = first
     `app.credentials.set` audit row;
   - map: some version of the app has `published_at` (first one = `done_at`);
   - persona: the tenant has any persona (personas are tenant-wide; ADR 0012 #7 uses the earliest as default);
   - knowledge: a source of this app or a tenant-wide source has status `ready`;
   - widget: a `widget`-channel session exists for the app (proof of installation). Allowed widget origins alone do
     not complete the step; the detail text says how many are configured.
   The pure part (`OnboardingBuilder`) is unit tested; the endpoint has integration tests.
2. **Time to live** = wall-clock time from creating the app to its first published map (`live_at`,
   `time_to_live_s`); before that the console shows the time elapsed since creation. The console compares it with
   the Phase 3 exit criterion (one working day = 8 hours). This measures calendar time, not our team's effort; effort
   tracking needs a human-entered log (open question).
3. **Wizard** at `/onboarding[/:appId]`: create app (admin; the allowlist starts as `base_url/**`), store the demo
   account (admin; `PUT .../credentials`, fields cleared after saving, never shown again), import a product map
   document as the next draft (editor; `POST .../maps/import`, report shown, link to the visual editor), links to
   Personas and Knowledge, and the widget `<script>` tag. The publishable widget key is not readable from any API, so
   admins get it from `GET /v1/settings/tenant` (decision 10); other roles see a `pk_live_...` placeholder.
4. **Visual product map editor** at `/apps/:appId/maps/:version/visual`, layered on the JSON editor's
   `MapEditorStore`: the JSON text stays the single source of truth, so validation, save (If-Match on a draft, a new
   draft version with `If-None-Match: *` otherwise) and publish behave exactly as in the JSON editor (ADR 0020 #7);
   visual edits rewrite the text immutably. Left: page list; middle: element boxes from `pages[].key_elements`
   (role + accessible name) with "add element"; right: page fields and the features on the page (name, description,
   talking points one per line, priority; add/remove). Renaming a page key renames feature references; removing a page
   drops it from features and removes features left without a page. **Diff vs published** compares by page key and
   feature name with the published version.
5. **Never-press** creates an `element` forbidden rule `{role, name_regex: "^<escaped name>$"}` through
   `POST /v1/apps/{id}/forbidden-rules` (admin+, audited). Rules are per app (ADR 0021 #6), so this applies to live
   demos at once, independent of map versions; the UI says so. An element is shown as never-press when an enabled
   element rule matches its role and name.
6. **Screenshots**: `screenshot_ref` is only a storage key; no endpoint serves screenshot URLs (object store signed
   URLs are not built). The middle panel shows a placeholder and draws element boxes as a grid, not at screen
   positions (no coordinates exist, and hard rule 1 keeps coordinates out of maps).
7. **Links**: new `GET /v1/links[?app_id=]` (editor+, newest 500, no token). The page creates one link (prefill,
   expiry, max uses; the URL is shown once with a copy button), uploads a bulk CSV and downloads the CSV with URLs,
   and lists links with uses, expiry and state (active / expired / used up). **Revoke is not built**: link tokens have
   no revoked column and rows are referenced by sessions; it needs a migration.
8. **Audit log**: new `GET /v1/audit-log` (admin+; `from`, `to`, `action` prefix, `entity_type`, `entity_id`,
   `(at, id)` cursor, `limit` 1-200). `core.audit_log` already has RLS and is append-only (migration 0001). The actor is
   resolved from `core.users`. The page shows a field-level before/after diff, filters, "load more" and a
   formula-safe CSV export of the loaded rows.
9. **Navigation by role**: sidebar items carry a minimum role (Links editor+, Settings and Audit log admin+) and the
   routes use `roleGuard`; the API's 403 stays the real check.
10. **Settings (tenant subset)**: new `GET/PUT /v1/settings/tenant` (admin+). GET returns name, slug, plan, region,
    monthly allowance, hard stop, retention days, recording defaults, allowed widget origins and the publishable
    widget key (public by design, ADR 0012 #2). PUT changes only the columns the app role may update (migration 0001
    grants: name, allowed_widget_origins, recording_enabled, meeting_recording_enabled); origins must be bare origins
    (`scheme://host[:port]`, lower-case, no path) the URL policy accepts; duplicates are dropped; the change is audited
    as `tenant.settings.update` with before/after. Plan, quota, region and retention stay ops-only.
11. **Leads**: `GET /v1/leads` (03-api.md 4.5, viewer+): visitors seen in the window, newest first, with session count,
    latest session and latest brief (score, next step, CRM sync status); `score` filters on the latest brief's score;
    `q` searches name, email, company. No cursor yet (newest `limit`, max 200). The page links "Open brief" to the
    latest session.

## Not built (no API or runtime behind it yet)
- Leads live signal feed (no SSE of lead signals; the events exist only per session) and "push to CRM" (task 3.3);
  Settings > Team, SSO, PII redaction, Usage & billing, Webhooks and API keys (no endpoints; tasks 3.3, 3.5, 3.6); Analytics (`GET /v1/analytics/overview` does not exist), Live thumbnails and silent
  watch (no thumbnail source, no viewer LiveKit token endpoint), playbook recorder (remote browser over LiveKit with
  click capture), test console with reasoning trace (needs a worker test session and LiveKit), forbidden-actions
  tester (no evaluation endpoint; rule matching lives in the worker guardrails).

- After merging main (tasks 3.3 and 3.6): `/v1/integrations` and `/v1/webhooks` now exist, but their console screens
  (Integrations cards, Settings > Webhooks) and a Leads "push to CRM" button are not part of this task; they stay
  for a follow-up console task. The Meetings page from main is kept and placed after Leads in the sidebar (viewer+).

## Consequences
- The OpenAPI document gains five paths; the console's request types for credentials, forbidden rules and links are
  checked against it in `api.models.spec.ts`.
- `GET /v1/links` returns prefill data including emails to editors, as the session list does for viewers (ADR 0012
  open question on masking applies here too).

## Open questions
- Should "time to live" count working hours or tracked effort instead of wall-clock time?
- Should the widget step accept an allowed origin as "installed" before the first session?
