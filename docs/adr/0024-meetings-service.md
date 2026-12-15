# 0024: Meetings schema and service (task 2.1)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16
- Context: prompts/phase-2-meetings.md task 2.1; docs/build/02-database.md (meetings), 03-api.md section 4.4,
  01-contracts.md section 3.6; ADR 0004 (meeting transport, worker side), ADR 0011 (migrations), ADR 0014 (messaging)

## Decisions
1. **Migration in Core.Api, code in Meetings.** EF owns migrations in Core.Api (02-database.md, ADR 0011), so the
   meetings DDL is `Data/Migrations/Sql/0003_meetings_{up,down}.sql` run by the EF migration `MeetingsSchema`
   (its target model is the unchanged Core.Api model: Core.Api does not map these tables). `DemoAgent.Meetings` has its
   own `MeetingsDb` (app role, RLS, the shared `TenantConnectionInterceptor`) that maps `meeting_bots` only;
   `participants` and `calendar_connections` get tables and RLS now and code in tasks 2.3 and 2.5.
2. **Deviations from the spec DDL**: tenant-safe composite FKs to `core.sessions` and `core.users` (as ADR 0011);
   `meeting_url_enc` is nullable so the retention job can delete it, with a CHECK that it is present until `left_at`;
   CHECK that `left_at` is set exactly for `left`/`failed`; extra columns `status_changed_at` (waiting-room timeout),
   `buyer_context` (to hand to the worker) and `created_at`; `provider` may be `fake`; `UNIQUE (provider,
   provider_bot_id)`; `UNIQUE (session_id, provider_participant_id)` on participants.
3. **Creating a bot creates its session.** `POST /v1/meetings/bots` inserts a `core.sessions` row (channel `meeting`,
   status `requested`) under RLS with the app's published map and the given (or first) persona; 409 `app_not_ready`
   without them. If the bot ends before a worker took the session, the session is closed (`failed`,
   `meeting_ended` or `worker_error`). Bot name = persona name. `recording: true` needs
   `tenants.meeting_recording_enabled`, else 400. Create/leave/pause/resume need role editor or higher; GET needs viewer.
4. **Meeting URL encryption.** ASP.NET Data Protection with AES-256-GCM (+HMACSHA256 config) and purpose
   `DemoAgent.Meetings.MeetingUrl.v1`. The key ring is stored through `ISecretStore` (`SecretStoreXmlRepository`,
   secret `internal/meetings/data_protection_keys`), so keys live in the vault, not on container disk. No XML encryptor:
   the vault is the protection at rest (Data Protection logs a warning about this). `DATA_PROTECTION_KEY` from
   `.env.example` is not used. Risks: two replicas creating the first key at the same moment can overwrite each other's
   write (the repository re-reads before writing; a vault adapter should use optimistic concurrency); with the file
   store, the dev vault must be writable by the Meetings container (compose mount is rw) and `gen_dev_secrets.py` now
   keeps existing vault entries instead of overwriting the file.
5. **The plaintext URL** exists only in memory: request body -> `Protect` -> row; row -> `Unprotect` -> provider call.
   `CreateBotRequest` and `BotJoinRequest` override `ToString`; logs carry ids and states only; transport errors carry
   the HTTP status only; webhook `sub_code` is kept only if it matches `^[a-z0-9_.-]{1,64}$`. Tests assert the stored
   bytes contain neither the passcode nor the host, and that no captured log line contains the URL.
6. **State machine** `scheduled -> joining -> waiting_room -> in_call -> left | failed`, plus `joining -> in_call`
   (no lobby) and `left`/`failed` from any open state. Every change is a conditional `UPDATE ... WHERE status = <read
   state>`, so racing webhooks, jobs and API calls cannot move a bot twice; same-state is a no-op; invalid or lost-race
   transitions are logged and ignored. Each change publishes `MeetingBotStateChanged` [`meeting.state`] (a failed
   publish is logged, not retried). Pause/resume (only `in_call`, else 409) and leave (when `in_call`) send
   `MeetingCommand` [`meeting.command.<session_id>`, TTL 30 s]; leave also calls the provider's leave and marks the
   bot `left` (`api_leave`; `cancelled` for a scheduled bot). Without `RABBITMQ_URL` (local/dev/test only) messages
   are logged instead of sent.
7. **Scheduling: Quartz.NET 4.10.0** (`Quartz.Extensions.Hosting`, Apache-2.0; Hangfire's licence is LGPL with paid
   tiers). The spec allows Hangfire or Quartz, so this is not a stack change. One-shot triggers (in-memory store) fire
   the join at `join_at - 60 s` and the waiting-room check at `+WAITING_ROOM_TIMEOUT_MIN`; a recurring sweep every
   30 s (ops role) re-finds due joins and overdue waiting rooms, so a restart loses nothing, and deletes
   `meeting_url_enc` 24 h after `left_at`. A join first claims the bot (`scheduled -> joining`), so the trigger and the
   sweep never send two bots. Jobs set the scope's tenant from the bot row (written under the requester's JWT tenant).
   A persistent Quartz store was not needed because the database is the source of truth.
8. **Waiting-room timeout**: leave via the provider, state `left` (`waiting_room_timeout`), and `INotifier.NotifyAsync`
   with ids only. `INotifier` is a small local interface with a logging default; **to be unified** with the email/Slack
   senders being built in DemoAgent.PostProcessing (they resolve the requester's address from `requested_by`).
9. **Ops role (BYPASSRLS) in Meetings** (extends the list in 02-database.md section 2): resolving a provider webhook
   to its bot and tenant (`provider`, `provider_bot_id`), the sweep queries and the URL purge, all in `OpsStore`. The
   tenant found is set on the request scope, like a widget key in Core.Api; everything else runs under RLS.
10. **Webhooks follow what Recall.ai actually sends** (Standard Webhooks, read from its public docs): headers
   `webhook-id`, `webhook-timestamp`, `webhook-signature` (`v1,<base64 HMAC-SHA256>` over `id.timestamp.body`, key
   = base64 after `whsec_`; several space-separated signatures allowed), legacy `svix-*` headers accepted. This replaces
   the generic `X-Signature`/`X-Timestamp` of 03-api.md section 1; the 5-minute window is kept (both directions).
   Idempotency on `webhook-id` with Redis `SET NX EX 86400` (in-memory without `REDIS_URL`, local/dev/test only); a
   failed handling forgets the id so the provider's retry is processed. Events mapped as 03-api.md 4.4 from
   `{"event", "data": {"bot": {"id"}, "data": {"sub_code"}}}`; unknown events and unknown bots get 200 and a log line.
   Without `RECALL_WEBHOOK_SECRET` the endpoint answers 503. Body capped at 64 KB.
11. **Recall adapter built without a key** from the public API reference: `POST /api/v1/bot/` with `meeting_url`,
   `bot_name`, `output_media.camera = {kind: webpage, config: {url: <stage>}}`, `metadata.meeting_bot_id`;
   `POST /api/v1/bot/{id}/leave_call/`; `Authorization: Token <key>`; base `https://<RECALL_REGION>.recall.ai`
   (default `us-east-1`). Not retried (bot creation is not idempotent); 15 s timeout. Unit-tested with a stub
   `HttpMessageHandler` only; it has never called Recall. Recording artefacts are not requested from Recall.
12. **Stage URL** given to the provider is `PUBLIC_BASE_URL/stage/?meeting_bot_id=<id>`. The room token and worker
    assignment for meeting sessions (AssignSession with the `meeting` block) are not part of this task.

## Consequences
- Not verified live: Recall request/response shapes, webhook payloads and signatures against a real workspace.
- A meeting session stays `requested` until worker assignment for meetings exists (task 2.3 / integration).
- The OpenAPI merge of Meetings endpoints into `packages/contracts/schemas/api/openapi.json` is not done.
- Migration number 0003 may collide with another parallel Core.Api migration: only the number needs renaming.
