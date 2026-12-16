# 03: REST API, authentication, errors, webhooks

Base URL: `https://api.<domain>/v1`. All traffic goes through `DemoAgent.Gateway` (YARP). JSON only,
`snake_case` properties, UTF-8. OpenAPI 3.1 document generated per service and merged at `/v1/openapi.json`;
the merged file is committed at `packages/contracts/schemas/api/openapi.json` and CI fails if it drifts.

## 1. Authentication
| Caller | Mechanism | Claims / headers |
| --- | --- | --- |
| Admin console users | OIDC (Authorization Code + PKCE) via our IdP (dev: fake IdP container); access token JWT, 15 min | `sub`, `tenant_id`, `role`, `email` |
| Widget (public) | Publishable key `pk_live_...` in `data-key` + Origin check against `tenants.allowed_widget_origins` | `X-Widget-Key`, `Origin` |
| Share link | Link token in URL path, validated server-side (hash lookup) | none |
| Internal services | Client-credentials JWT from IdP, audience per service, 5 min | `scope` e.g. `sessions:write` |
| Worker | Short-lived JWT minted by Orchestrator inside `AssignSession`, scoped to one session | `session_id`, `tenant_id`, `scope=worker` |
| Provider webhooks | HMAC-SHA256 signature header verified with provider secret; reject if timestamp > 5 min old | `X-Signature`, `X-Timestamp` |
| Tenant API keys (Phase 3) | `Authorization: Bearer sk_live_...`, hashed at rest, scoped | `scopes[]` |
| Platform operators | Same IdP JWT plus a separate `ops_role=ops` claim; only `/v1/ops/*` accepts it (ADR 0041) | `sub`, `ops_role` |
| Worker test job | Short-lived JWT minted by Orchestrator inside `RunTestJob`, scoped to one job (ADR 0041) | `job_id`, `tenant_id`, `scope=worker` |

Roles: `owner` (everything incl. billing, users), `admin` (config + publish), `editor` (edit drafts, cannot publish or
change forbidden rules), `viewer` (read only, sessions and briefs).
A `core.users` row bound to the token's `sub` caps the token's role, a removed user is refused (403) and every call of
a suspended tenant is refused (403 `forbidden`, "The tenant is suspended."); see section 4.7 (ADR 0041).

## 2. Rate limits (Gateway, Redis sliding window)
| Route group | Limit |
| --- | --- |
| `POST /v1/sessions` (widget) | 10 per IP-hash per hour; 3 concurrent per visitor email; tenant concurrency = plan limit |
| Admin APIs | 600 per user per minute |
| Webhooks inbound | 100 per second per provider |
Exceeding returns `429` with `Retry-After`.

## 3. Error format (RFC 9457)
```json
{ "type": "https://errors.demoagent.dev/quota_exceeded", "title": "Monthly minutes allowance reached",
  "status": 402, "detail": "Tenant has used 1000 of 1000 minutes this month.", "instance": "/v1/sessions",
  "trace_id": "4bf92f3577b34da6a3ce929d0e0e4736", "errors": null }
```
| code | HTTP | When |
| --- | --- | --- |
| `validation_failed` | 400 | body/params invalid; `errors` = `{field: [messages]}` |
| `unauthorized` | 401 | missing/invalid token |
| `forbidden` | 403 | role lacks permission or origin not allowed |
| `not_found` | 404 | entity missing or other tenant's |
| `conflict` | 409 | version conflict (use `If-Match` ETag on PUT) |
| `quota_exceeded` | 402 | allowance reached with hard stop |
| `no_capacity` | 503 | no warm worker within 3 s; `Retry-After: 5` |
| `rate_limited` | 429 | |
| `captcha_required` | 429 | widget: too many sessions from one client address in the last hour; retry with `X-Captcha-Token` (ADR 0028) |
| `app_not_ready` | 409 | target app has no published map |
| `internal` | 500 | |

## 4. Endpoints

### 4.1 Sessions
**POST /v1/sessions** (widget or link)
Request:
```json
{ "app_id": "0193c6a1-...", "channel": "widget", "link_token": null,
  "visitor": { "name": "Priya", "email": "priya@acme.com", "company": null },
  "language": "en", "page_url": "https://acme.com/pricing", "utm": { "source": "google" } }
```
Response `201`:
```json
{ "session_id": "0193c6f2-...", "livekit_url": "wss://lk.example", "token": "<visitor jwt, 35 min>",
  "persona": { "name": "Ava", "avatar_url": "...", "languages": ["en","hi"] }, "max_minutes": 30 }
```
Steps: validate key + origin -> load app (published map required) -> quota check -> upsert visitor -> insert session
(`requested`) -> Orchestrator `AssignWorkerAsync` (timeout 3 s) -> mint LiveKit visitor token (room `s_<session_id>`,
can publish audio only, can subscribe) -> return. p95 latency target 400 ms.

**GET /v1/sessions/{id}**: status, timestamps, end_reason, brief (if ready), links (signed URLs, 15 min).
**POST /v1/sessions/{id}/end**: `{ "reason": "admin_ended" }` -> sends command to worker; 202.
**GET /v1/sessions?from=&to=&channel=&lead_score=&q=&cursor=&limit=50**: cursor pagination (`next_cursor`).
**GET /v1/sessions/{id}/events?after=&limit=500**: event list for replay.
**GET /v1/sessions/live**: sessions with status `live` (for Live sessions page), refreshed via SSE at `/v1/sessions/live/stream`.

### 4.2 Target apps and product maps
| Method | Path | Notes |
| --- | --- | --- |
| POST | /v1/apps | name, base_url, url_allowlist[], login_method, optional `login_url_globs[]`, `home_marker` (the app's login hints win over the map's, ADR 0041); credentials sent once to `PUT /v1/apps/{id}/credentials`. Responses show `has_credentials`, `has_totp`, `login_url_globs`, `home_marker` |
| PUT | /v1/apps/{id}/credentials | `{ "username": "...", "password": "...", "totp_secret": null }` or SSO test-user details -> stored in secret store; response never echoes |
| PUT | /v1/apps/{id}/credentials/totp | admin; `{ "totp_secret": "<base32>" \| null }` sets or clears only the TOTP secret (secret store only); 409 before credentials exist |
| POST | /v1/apps/{id}/test-login | admin; queues a short login check in a ready worker (`RunTestJob` via the Orchestrator) -> `202 { job_id, kind, status }`, `Location: /v1/jobs/{job_id}`; poll for `status` `succeeded`/`failed` and `result.report = { ok, message }`. 503 `no_capacity` without a worker/Orchestrator/broker; 409 while one runs; no result in 5 min -> `failed` (ADR 0041) |
| GET | /v1/apps/{id}/maps | versions list |
| GET | /v1/apps/{id}/maps/{version} | full map: pages, features, rules |
| PUT | /v1/apps/{id}/maps/{version} | draft only; `If-Match` required |
| POST | /v1/apps/{id}/maps/{version}/publish | admin+; validates: >= 1 page, every feature page_key exists, playbooks' page_keys exist |
| POST | /v1/apps/{id}/maps/import | editor+; JSON in the export format (docs/runbooks/product-map-format.md); creates the next draft + playbooks; adding forbidden rules needs admin+ |
| GET | /v1/apps/{id}/maps/{version}/export | the import format, for round trips (ADR 0021) |
| POST | /v1/apps/{id}/explore | starts explorer job -> `{ job_id }`; progress via `GET /v1/jobs/{job_id}` |
| CRUD | /v1/apps/{id}/forbidden-rules | admin+ only; every change audit-logged |
| CRUD | /v1/apps/{id}/playbooks | `POST .../{pid}/publish`, `POST .../{pid}/test` (editor; runs once in a worker like test-login: 202 + job, `result.report = { ok, message, failed_step }`) |
| GET | /v1/jobs/{id} | viewer; explorer, replay and test jobs: status, progress, result, error (ADR 0031, 0041) |

### 4.3 Personas, knowledge, links
- CRUD `/v1/personas`; `POST /v1/personas/{id}/preview-voice` `{ "text": "...", "language": "hi" }` -> audio URL.
- CRUD `/v1/knowledge-sources`; `POST /v1/knowledge-sources/{id}/ingest`; `POST /v1/knowledge/upload` (multipart, max 50 MB, pdf/docx/pptx/md/txt).
- `POST /v1/knowledge/search` `{ "query": "...", "top_k": 5, "app_id": "..." }` (used by worker and the admin test console). `top_k` 1-8; admins (viewer+) may pass `app_id` (else all sources); workers (worker JWT) always search their session's app; tenant-wide sources (no app) are always included. Response `{ "results": [ { chunk_id, source_id, doc_uri, doc_title, heading_path, text, language, score } ] }` (ADR 0017).
- `POST /v1/links` `{ app_id, prefill: {name,email,company,role,reason_contacted}, expires_in_days: 14, max_uses: 5 }` -> `{ url, token_shown_once }`.
- `POST /v1/links/bulk` CSV upload -> CSV with URLs (for sequences). Merge-field docs for HubSpot/Outreach/Apollo in Phase 2.

### 4.4 Meetings
**POST /v1/meetings/bots**
```json
{ "meeting_url": "https://zoom.us/j/123?pwd=...", "app_id": "...", "persona_id": "...",
  "join_at": null, "buyer_context": { "company": "Acme", "notes": "Interested in reports" },
  "recording": false }
```
Response `201`: `{ "meeting_bot_id": "...", "session_id": "...", "status": "joining" }`.
Platform detected from URL host: `zoom.us`/`*.zoom.us` -> zoom; `teams.microsoft.com`/`teams.live.com` -> teams;
`meet.google.com` -> meet; else 400 `validation_failed`.
- `GET /v1/meetings/bots/{id}`; `POST /v1/meetings/bots/{id}/leave`; `POST .../pause`; `POST .../resume`.
- `POST /v1/hooks/meeting-provider`: verify signature; idempotency on provider event id (Redis set, 24 h); map events:
  `bot.joining_call`->joining, `bot.in_waiting_room`->waiting_room, `bot.in_call_recording|in_call_not_recording`->in_call,
  `bot.call_ended|bot.done`->left, `bot.fatal`->failed. Unknown events logged and ignored.

### 4.5 Leads, analytics, usage
- `GET /v1/leads?score=&from=&to=&q=` visitors with latest brief.
- `GET /v1/analytics/overview?from=&to=` -> sessions, completion_rate, avg_duration_s, meetings_booked, top_features[], unanswered_questions[].
- `GET /v1/usage/current` -> `{ month, minutes_used, allowance, pct }`.

### 4.6 Privacy
- `POST /v1/privacy/delete-visitor` `{ "email": "..." }` -> 202; deletes within 24 h.
- `GET /v1/privacy/export-visitor?email=` -> JSON export (owner only).

### 4.7 Users (tenant admin, ADR 0041)
| Method | Path | Notes |
| --- | --- | --- |
| GET | /v1/users | admin; users except removed ones: `id, email, display_name, role, status (invited\|active), invited_at, last_login_at` |
| GET | /v1/users/me | viewer; the caller's row; at first sign-in binds an `invited` row with the token's `email` to its `sub` (`active`) |
| POST | /v1/users/invitations | owner; `{ email, display_name, role }` -> `201 { user, email_sent }`; invitation email via SMTP; 409 if the email is already a user |
| PUT | /v1/users/{id}/role | owner; `{ role }`; 409 when it would leave the tenant without an owner |
| DELETE | /v1/users/{id} | owner; marks the user `removed` (kept for audit; their tokens get 403); 409 for the last owner |
No IdP calls are made: users still need an IdP account with the tenant's claims. All changes are audit-logged.

### 4.8 Ops tenants (platform operators only, ADR 0041)
Requires the `ops_role=ops` claim. The tenant is the `{tenantId}` path parameter only (never body or query, hard rule 7).
Every write adds an `audit_log` row in that tenant with the operator's `sub`.
| Method | Path | Notes |
| --- | --- | --- |
| POST | /v1/ops/tenants | `{ name, slug, plan, region?, monthly_minutes_allowance?, hard_stop_at_allowance?, allowed_widget_origins?, owner_email, owner_display_name }` -> `201 { tenant, owner_user_id, invitation_email_sent }`; generates the widget key; invites the first owner |
| GET | /v1/ops/tenants/{tenantId} | the tenant (plan, quota, status, widget key) |
| PUT | /v1/ops/tenants/{tenantId}/plan | `{ plan, monthly_minutes_allowance?, hard_stop_at_allowance? }` |
| POST | /v1/ops/tenants/{tenantId}/suspend | `{ reason }`; admin calls and new sessions of the tenant get 403 (other replicas within 30 s) |
| POST | /v1/ops/tenants/{tenantId}/reactivate | |

## 5. Outbound webhooks to tenants
Events: `session.started`, `session.ended`, `brief.ready`, `meeting.booked`, `meeting.bot_state`.
Body: `{ "id", "type", "created_at", "data": {...} }`. Headers: `X-DemoAgent-Signature: t=<unix>,v1=<hex hmac-sha256(secret, t + "." + body)>`.
Retries: 1 min, 5 min, 30 min, 2 h, 6 h, then mark failed. Delivery log visible in admin console.

## 6. CRM mapping (Integrations service)
| Our field | HubSpot | Salesforce |
| --- | --- | --- |
| visitor.email | contact.email | Lead.Email |
| visitor.name | firstname/lastname split on first space | Lead.FirstName/LastName |
| company | company (and associated Company by domain) | Lead.Company |
| role | jobtitle | Lead.Title |
| lead_score | custom property `demoagent_lead_score` | custom field `DemoAgent_Lead_Score__c` |
| brief summary + link | Note engagement on contact | Task (Subject "AI demo", Description = brief) |
| next_step | custom `demoagent_next_step` | `DemoAgent_Next_Step__c` |
Create custom properties on connect (OAuth install flow). Upsert by email. Retries with Polly (3 tries, jittered backoff),
then `crm_sync_status = failed` with detail.
