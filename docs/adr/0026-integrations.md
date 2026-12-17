# 0026: Integrations: CRM sync, OAuth installs, outbound webhooks, booking providers (task 3.3)

Status: accepted
Date: 2026-12-16

## Context
Task 3.3 adds HubSpot, Salesforce, Zoho CRM and Freshsales sync of the lead and brief, outbound webhooks
(03-api.md section 5), CRM field mapping (03-api.md section 6), a delivery log, and a per-persona `book_meeting`
provider. PostProcessing (ADR 0019) already writes the brief and publishes `BriefReady`; email and Slack delivery
stay there. No vendor account or key exists, and none may be created, so every vendor adapter is written from the
vendors' public API docs and tested only against recorded request/response shapes (hard rule 11).

## Decisions
1. **Where the code lives.** Domain logic (connectors, OAuth token client, CRM sync, webhook signing, SSRF guard,
   dispatcher, message handlers) is in `DemoAgent.Integrations`. Admin REST lives in Core.Api, which owns the
   database, the OpenAPI document and the `/v1/**` Gateway route: `GET /v1/integrations`,
   `POST /v1/integrations/{hubspot|salesforce|zoho}/install`, `PUT /v1/integrations/freshsales`,
   `DELETE /v1/integrations/{id}`, `/v1/webhooks` (CRUD + `rotate-secret`), and the delivery log
   `GET /v1/integrations/deliveries[/{id}]`, `POST /v1/integrations/deliveries/{id}/retry`. The only public
   Integrations route is the OAuth callback `GET /v1/hooks/oauth/{type}/callback` (Gateway `/v1/hooks/**`, anonymous).
2. **OAuth install.** Core.Api stores a row in `core.oauth_states` (SHA-256 of a 256-bit random `state`, a PKCE
   verifier, the tenant from the JWT, the user, 10 minute expiry) and returns the vendor authorize URL. The callback
   consumes the row (single use, `DELETE ... RETURNING`, expiry checked) so the tenant comes from the server-side row,
   never from the request (hard rule 7). PKCE S256 is sent to Salesforce; HubSpot and Zoho rely on `state` plus the
   client secret. The code is exchanged server-side; access and refresh tokens and their expiry are stored ONLY in
   `ISecretStore` at `tenant/{tid}/integrations/{type}/oauth` (hard rule 4). `core.integrations.config` keeps
   non-secret data only (Salesforce `instance_url`, Zoho `api_domain`/`accounts_server`, field names, `fields_ready`,
   `connected_by`), and vendor hosts in it are checked against allowlists (`*.salesforce.com`, `*.force.com`,
   `www.zohoapis.<region>`, `accounts.zoho.<region>`, `<alias>.myfreshworks.com`) before any token is sent. The
   browser lands on a fixed `{ADMIN_CONSOLE_URL}/settings/integrations?integration=<type>&result=connected|denied|expired|failed`
   with `Referrer-Policy: no-referrer`. With fake connectors and no client id (local/dev/test) the install URL points
   straight at our callback with `code=fake-code`, so the whole flow runs without a vendor.
3. **Ops role in Integrations.** Two queries need to cross tenants and use `POSTGRES_OPS_CONNECTION`: consuming an
   OAuth state (the tenant is not known yet) and claiming due webhook deliveries (`FOR UPDATE SKIP LOCKED`, lease in
   `locked_until`). Both return ids only; all reads and writes of rows then run as the app role with `app.tenant_id`
   set (`TenantSqlScope`). This widens 02-database.md's "ops only in PostProcessing metering and Orchestrator".
   SECURITY DEFINER functions were rejected because their owner (migrator) is itself subject to FORCE RLS.
4. **Token refresh.** Access tokens are refreshed 2 minutes before `expires_at`, and once more after a 401. A
   rejected refresh (or no refresh token) marks the integration `error` with "reconnect" so the console can prompt
   a reinstall. A vendor that sends no new refresh token keeps the old one.
5. **Custom fields.** On install (and lazily before the first sync while `fields_ready` is false): HubSpot contact
   properties `demoagent_lead_score`, `demoagent_next_step` (409 = exists); Salesforce Lead custom fields
   `DemoAgent_Lead_Score__c`, `DemoAgent_Next_Step__c` via the Tooling API when a tooling query does not find them;
   Zoho Leads fields by label, storing the API names Zoho generates. Freshsales has no public API to create custom
   fields: the admin creates `cf_demoagent_lead_score` and `cf_demoagent_next_step`; we only check and record
   `missing_fields` (they are left out of the upsert until present). A field failure never blocks the connection.
6. **Mapping and sync (03-api.md section 6).** Contact/lead is upserted by email (HubSpot batch upsert with
   `idProperty=email`; Salesforce SOQL lookup of an unconverted Lead, then PATCH or POST; Zoho `Leads/upsert` with
   `duplicate_check_fields=Email`; Freshsales `contacts/upsert`). Name is split on the first space; the company is
   the brief's company or the email domain unless it is a free-mail domain; HubSpot also finds-or-creates the company
   by domain and associates it. A note/activity titled "AI demo" carries the brief summary, next step, lead score and
   the console link (HubSpot note assoc type 202, Salesforce completed Task, Zoho Note, Freshsales note). A visitor
   without a usable email is `skipped`. Only CRMs listed in `BriefReady.crm_targets` and still `connected` are synced.
7. **Retries.** CRM: Polly, 3 tries, exponential with jitter from `CRM_RETRY_BASE_DELAY_MS`, for transient failures
   (network, 408/429/5xx); 4xx is permanent; 401 forces a refresh. A failed CRM sync sets `briefs.crm_sync_status =
   failed` with per-CRM detail; a redelivered `BriefReady` (RabbitMQ retry or DLQ replay) tries failed CRMs again and
   skips succeeded ones. Known limitation: if a note POST succeeded but its response was lost, a retry can add a
   second note. CRM deliveries cannot be retried from the API (409) in this task.
8. **Delivery log.** One table `core.integration_deliveries` for CRM and webhook attempts, `UNIQUE (integration_id,
   event_id)` for idempotency. `event_id`: brief id (CRM and `brief.ready`), session id (`session.ended`), the
   worker's event id (`session.started`, `meeting.booked`). It stores status, attempts, next attempt, last HTTP
   status, a short error (never a response body) and the vendor record id. Webhook rows keep the exact signed
   payload so retries resend identical bytes. Deleting a visitor (privacy endpoint) deletes the deliveries of their
   sessions.
9. **Outbound webhooks.** Endpoints are `core.integrations` rows of type `webhook` (config `{url, events,
   description}`), at most 10 per tenant; the signing secret (`whsec_` + 32 random bytes) is in the secret store,
   shown once on create and rotate. Body: `{id, type, created_at, data}`; headers `X-DemoAgent-Signature:
   t=<unix>,v1=<hex HMAC-SHA256(secret, "<t>.<body>")>`, `X-DemoAgent-Event`, `X-DemoAgent-Delivery`. Receivers
   should reject timestamps older than 5 minutes. A 2xx is success; anything else, a timeout or a refused target is
   retried after 1 m, 5 m, 30 m, 2 h, 6 h; after 6 attempts the row is `failed` (dead-lettered) and an admin can retry
   it. A disconnected endpoint fails its pending rows. The dispatcher polls every `WEBHOOK_POLL_SECONDS`.
10. **SSRF protection.** The URL must be https (http only with `WEBHOOK_ALLOW_PRIVATE_TARGETS` in local/dev/test),
    without user info; the host is resolved at connect time inside `SocketsHttpHandler.ConnectCallback` and every
    address must be public (loopback, RFC 1918, CGNAT, link-local incl. 169.254.169.254, ULA, multicast,
    documentation ranges and IPv4-mapped/NAT64/6to4 forms of those are refused), which also defeats DNS rebinding.
    No redirects, no proxy, response bodies are never read. Core.Api also validates the URL on save (`UrlPolicy`).
11. **Events emitted.** `brief.ready` (BriefReady, data = ids, lead score and the stored brief, which PostProcessing
    already masks), `session.ended` (own queue `session.completed.integrations`), `session.started` and
    `meeting.booked` (own queue `session.events.integrations`; booking payload limited to `provider`, `slot_iso`).
    `meeting.bot_state` can be subscribed but is not emitted yet: `MeetingBotStateChanged` carries no `tenant_id`.
12. **Booking providers.** `core.personas.booking_provider` (`link` default, `hubspot_meetings`, `calendly`,
    `google_calendar`). For non-`link` providers `booking_link` must be an https link of that provider
    (`meetings.hubspot.com`/`meetings-*.hubspot.com/<path>`, `calendly.com/<path>`, `calendar.app.google/<id>` or
    `calendar.google.com/calendar/appointments/...`). No calendar API is called; the worker offers the link.
    **Worker contract (additive):** the worker session context's `persona` keeps `booking_link` and gains
    `booking: {provider, url} | null`. The worker's `PersonaInfo` ignores unknown fields, so the existing
    `StaticBookingLink` path keeps working unchanged; it can later read `booking.provider` to word the offer.
13. **Fakes.** `CRM_CONNECTORS=fake` (default; refused outside local/dev/test) wires in-memory connectors and a fake
    token endpoint. `live` wires typed `HttpClient`s (no redirects, `CRM_HTTP_TIMEOUT_SECONDS`).
14. **Logging (hard rule 12).** Logs carry tenant, integration type/id, delivery id, status code and failure kind;
    never tokens, codes, secrets, emails, URLs with secrets or response bodies. Metric
    `integration_deliveries_total{kind,target,outcome}`.
15. **Migration.** `0009_integrations` (EF `20261216235900_Integrations`): `oauth_states` and
    `integration_deliveries` with RLS (ENABLE + FORCE, `tenant_isolation`), `UNIQUE (tenant_id, id)` on
    integrations for the composite FK, `integrations.updated_at`, one live CRM row per type per tenant, and
    `personas.booking_provider`. Written as 0004 on the task branch and renumbered to 0009 when main (0004-0008)
    was merged in; the EF id already sorts after main's latest, `20261216140000_MeetingEntryPoints`.

## Assumptions
- Vendor endpoints and payloads follow current public docs (HubSpot CRM v3/v4, Salesforce REST v62.0 and Tooling
  API, Zoho CRM v6, Freshsales `/crm/sales/api`); none was called. Live tests are left for a human with accounts.
- Scopes: HubSpot `crm.objects.contacts.read/write crm.objects.companies.read/write crm.schemas.contacts.read/write oauth`;
  Salesforce `api refresh_token`; Zoho `ZohoCRM.modules.leads.ALL,ZohoCRM.modules.notes.CREATE,ZohoCRM.settings.fields.ALL`
  with offline access.
- Disconnect overwrites the stored secret with an empty one (ISecretStore has no delete); tokens are not revoked at
  the vendor.

## Consequences
- Integrations needs `POSTGRES_OPS_CONNECTION` and a writable secret store (compose mounts `run/secrets` read-write
  for it).
- New RabbitMQ queues `session.completed.integrations` and `session.events.integrations`.
- Admin console UI for integrations/webhooks/delivery log is not built in this task.

## Open questions
- Salesforce field-level security for the new custom fields must be granted by the tenant admin; should we ship a
  permission set via the Metadata API?
- Should CRM deliveries be manually retriable (re-run a sync from the console)?
- `meeting.bot_state` webhooks need `tenant_id` on `MeetingBotStateChanged` (contract change, owner: Meetings).
