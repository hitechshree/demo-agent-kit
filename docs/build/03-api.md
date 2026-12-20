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

Roles: `owner` (everything incl. billing, users), `admin` (config + publish), `editor` (edit drafts, cannot publish or
change forbidden rules), `viewer` (read only, sessions and briefs).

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
| POST | /v1/apps | name, base_url, url_allowlist[], login_method; credentials sent once to `PUT /v1/apps/{id}/credentials` |
| PUT | /v1/apps/{id}/credentials | `{ "username": "...", "password": "..." }` or SSO test-user details -> stored in secret store; response never echoes |
| GET | /v1/apps/{id}/onboarding | viewer+; onboarding checklist (app, credentials, map, persona, knowledge, widget) and time to live, derived from existing data (ADR 0033) |
| POST | /v1/apps/{id}/test-login | worker-less login check using a short-lived browser job; returns `{ ok, screenshot_url, message }` |
| GET | /v1/apps/{id}/maps | versions list |
| GET | /v1/apps/{id}/maps/{version} | full map: pages, features, rules |
| PUT | /v1/apps/{id}/maps/{version} | draft only; `If-Match` required |
| POST | /v1/apps/{id}/maps/{version}/publish | admin+; validates: >= 1 page, every feature page_key exists, playbooks' page_keys exist |
| POST | /v1/apps/{id}/maps/import | editor+; JSON in the export format (docs/runbooks/product-map-format.md); creates the next draft + playbooks; adding forbidden rules needs admin+ |
| GET | /v1/apps/{id}/maps/{version}/export | the import format, for round trips (ADR 0021) |
| POST | /v1/apps/{id}/explore | starts explorer job -> `{ job_id }`; progress via `GET /v1/jobs/{job_id}` |
| CRUD | /v1/apps/{id}/forbidden-rules | admin+ only; every change audit-logged |
| CRUD | /v1/apps/{id}/playbooks | `POST .../{pid}/publish`, `POST .../{pid}/test` (runs once in a worker, returns result + recording) |

### 4.3 Personas, knowledge, links
- CRUD `/v1/personas`; `POST /v1/personas/{id}/preview-voice` `{ "text": "...", "language": "hi" }` -> audio URL.
- CRUD `/v1/knowledge-sources`; `POST /v1/knowledge-sources/{id}/ingest`; `POST /v1/knowledge/upload` (multipart, max 50 MB, pdf/docx/pptx/md/txt).
- `POST /v1/knowledge/search` `{ "query": "...", "top_k": 5, "app_id": "..." }` (used by worker and the admin test console). `top_k` 1-8; admins (viewer+) may pass `app_id` (else all sources); workers (worker JWT) always search their session's app; tenant-wide sources (no app) are always included. Response `{ "results": [ { chunk_id, source_id, doc_uri, doc_title, heading_path, text, language, score } ] }` (ADR 0017).
- `POST /v1/links` `{ app_id, prefill: {name,email,company,role,reason_contacted}, expires_in_days: 14, max_uses: 5 }` -> `{ url, token_shown_once }`.
- `GET /v1/links?app_id=` (editor+): links newest first, without tokens: `{id, app_id, prefill, created_at, expires_at, max_uses, uses}` (ADR 0033).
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
- Entry points (ADR 0034):
  - `GET /v1/meetings/bots?limit=` (viewer): `{ "items": [bot...] }`, newest first; each bot has `source`
    (`api|slack|calendar|widget`) and `title` (calendar event title or null). Never the meeting URL.
  - Widget "Join my meeting instead": `POST /v1/meetings/bots` without `Authorization`, with `X-Widget-Key` and the
    page `Origin`; body `{ "meeting_url", "app_id", "visitor_id" }`. 1 per visitor per 24 h (429 + `Retry-After`),
    plus the Gateway's per-client daily limit. Recording is off.
  - `GET|PUT /v1/meetings/settings` (viewer | admin): `agent_address`, `slack_team_id`, `slack_default_app_id`,
    `slack_timezone`; the view adds `agent_address_default`, `slack_enabled`, `calendar_providers`.
  - `POST /v1/meetings/calendar/authorize` `{ "provider": "google|outlook" }` -> `{ "authorization_url" }` (editor);
    `POST /v1/meetings/calendar/connections` `{ "code", "state" }` (editor, from the console callback page);
    `GET .../connections` (viewer); `PATCH .../connections/{id}` `{ "auto_join_rule", "app_id" }`,
    `DELETE .../connections/{id}`, `POST .../connections/{id}/sync` (editor; owner or admin).
  - `POST /v1/hooks/slack/commands`: Slack slash command `/demo-agent join <url> [at HH:MM] [app <name>]`, verified
    with the v0 signing secret (5-minute window); ephemeral reply; status updates to the command's `response_url`.
- `PUT /internal/v1/worker/meeting/participants` (Core.Api, worker JWT only, not routed by the Gateway; ADR 0038):
  `{ "participants": [ { "provider_participant_id", "display_name", "email"?, "is_host", "first_seen_at", "talk_time_s" } ] }`
  (max 200), upserted into `meetings.participants` for the token's session; 204; 409 when the session is not an active
  meeting session.

### 4.5 Leads, analytics, usage
- `GET /v1/leads?score=&from=&to=&q=&limit=` visitors with latest brief (viewer+; `score` = latest brief's score; newest `limit` <= 200, ADR 0033).
- `GET /v1/audit-log?from=&to=&action=&entity_type=&entity_id=&cursor=&limit=` (admin+): audit rows newest first with actor and before/after; `action` is a prefix (ADR 0033).
- `GET /v1/settings/tenant`, `PUT /v1/settings/tenant` (admin+): plan facts, widget key; PUT changes name, allowed widget origins and recording defaults only (ADR 0033).
- `GET /v1/analytics/overview?from=&to=` -> sessions, completion_rate, avg_duration_s, meetings_booked, top_features[], unanswered_questions[].
- `GET /v1/usage/current` (viewer+) -> `{ month, minutes_used, allowance, pct }` plus `plan`, `alert_level`
  (`none`/`warning` from 80 %/`reached` from 100 %), `hard_stop`, `blocked`, `sessions`, `cost_usd`, `alert_80_sent_at`,
  `alert_100_sent_at` (console banner; ADR 0027).
- `GET /v1/usage/export?month=YYYY-MM` (admin+) -> `text/csv`, one row per metered session of that UTC month
  (`month,session_id,app_id,app_name,channel,status,end_reason,started_at,ended_at,duration_s,billed_minutes,cost_usd`);
  no visitor data; cells guarded against formula injection.
- `PUT /v1/usage/settings` (owner) `{ "hard_stop": true }` -> current usage; audit-logged. With the hard stop on and the
  allowance used up, `POST /v1/sessions` answers 402 `quota_exceeded`.

### 4.6 Privacy
- `POST /v1/privacy/delete-visitor` `{ "email": "..." }` -> 202; deletes within 24 h.
- `GET /v1/privacy/export-visitor?email=` -> JSON export (owner only).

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
