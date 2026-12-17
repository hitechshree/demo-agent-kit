# 0034: Meeting entry points: console, Slack, calendars, widget (task 2.5)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16
- Context: prompts/phase-2-meetings.md task 2.5; docs/build/06-frontend.md 3.2, 03-api.md, 02-database.md
  (`meetings.calendar_connections`); ADR 0013 (gateway limits), 0018 (widget), 0020 (admin console), 0024 (meetings)

## Decisions
1. **Code lives in `DemoAgent.Meetings/EntryPoints/{Slack,Calendar,Widget,Settings}`, not Integrations.** Every entry
   point ends in `MeetingBotService.CreateAsync`, the tables are in the `meetings` schema, and task 3.3 is changing
   Integrations in parallel. Shared-file edits are additive (`MeetingsSetup`, Gateway routes, fixture).
2. **Migration `0008_meeting_entry_points`** (Core.Api, as ADR 0024): `meeting_bots.source`
   (`api|slack|calendar|widget`) and `title` (calendar event title); `calendar_connections.app_id`, `status`
   (`active|error|revoked`), `last_synced_at`, `last_error`, `UNIQUE (tenant_id, user_id, provider)`; new tables
   `calendar_events` (event -> bot, for idempotent sync), `entry_settings` (agent address, Slack team id, default app,
   time zone) and `bot_status_subscriptions` (encrypted Slack `response_url`). All three have forced RLS.
   Numbered 0008 (EF `20261216140000_MeetingEntryPoints`) after merging main (0005-0007 came from other tasks).
3. **One create endpoint.** The widget calls the same `POST /v1/meetings/bots`. With no `Authorization` header and an
   `X-Widget-Key`, the Meetings endpoint resolves the key (ops role, like Core.Api's widget key resolver), requires the
   `Origin` to be one of the tenant's widget origins, validates the URL with `MeetingPlatforms`, and takes the tenant
   only from the key (hard rule 7). Body: `meeting_url`, `app_id`, `visitor_id`. Recording is always off; no persona
   choice; `requested_by` is null. **1 join per visitor per 24 h**, keyed by `sha256(tenant:visitor_id)` in Redis
   (memory without `REDIS_URL`); a rejected request releases the slot. The Gateway routes this anonymous call by
   header match, applies the widget CORS/key checks and a per-client daily limit (`WIDGET_MEETING_RATE_LIMIT_PER_DAY`,
   default 5). The visitor id is client-chosen, so the real abuse limit is the per-IP one.
4. **Slack `/demo-agent`** at `POST /v1/hooks/slack/commands`: v0 signature (`HMAC-SHA256("v0:ts:body")`), 5-minute
   window, `CryptographicOperations.FixedTimeEquals`, 16 KB body cap, replay dedup on the signature (Redis
   deduplicator from ADR 0024). An admin links a workspace by entering its **team id** in Meetings settings (unique
   across tenants); any member of that workspace may use the command (requested_by null). `at HH:MM` is read in the
   workspace time zone set in settings (default UTC); a time more than 5 minutes past means tomorrow. App: `app <name>`
   (case-insensitive), else the default app, else the tenant's only app. The reply is ephemeral and immediate; the join
   is handed to the scheduler so Slack's 3-second limit holds.
5. **Slack status updates** go to the command's `response_url` (Slack allows 5 posts in 30 minutes), stored encrypted
   with Data Protection (purpose `...SlackResponseUrl.v1`) and only to hosts in `SLACK_WEBHOOK_HOSTS`. Each bot state
   change claims one use atomically, then posts. Updates after 30 minutes (e.g. a meeting scheduled for tomorrow) are
   lost; a bot-token based DM is future work.
6. **Calendars by polling, not push.** `CalendarPollJob` (Quartz, every `CALENDAR_POLL_INTERVAL_MIN`) reads events in
   the next `CALENDAR_LOOKAHEAD_HOURS` for every non-revoked, non-manual connection. Push (Google watch channels,
   Graph subscriptions) needs a public HTTPS endpoint and domain verification, and renewal; polling is enough for
   meetings scheduled ahead. Rules: `invited_agent_address` (default), `external_attendees` (an attendee outside the
   owner's email domain), `manual`. A moved event cancels the waiting bot and schedules a new one; a cancelled or
   removed event cancels its bot. Bots from calendars carry the event title and the connection owner as requester.
7. **OAuth.** Scopes: Google `calendar.events.readonly` (offline access), Microsoft `offline_access Calendars.Read`.
   The redirect URI is the console route `<ADMIN_CONSOLE_URL>/meetings/calendar/callback`; that page posts `code` and
   `state` to `POST /v1/meetings/calendar/connections` with the user's JWT. `state` is a 10-minute Data Protection
   token bound to tenant, user and provider. Tokens are stored only in `ISecretStore` under
   `tenant/<id>/calendar/<connection>`; `ISecretStore` has no delete, so disconnect overwrites them with an empty
   value. Provider errors keep only a short code (`invalid_grant`, `http_500`); 401/403/`invalid_grant` mark the
   connection `revoked`. The adapters follow the public docs and were **never called**: no OAuth apps exist. Tests use
   `FakeCalendarProvider` and stub HTTP handlers.
8. **Agent address** = the custom address from settings, else `demo@<tenant-slug>.<MEETING_AGENT_EMAIL_DOMAIN>`.
   Receiving mail at that address is not needed: the agent only looks for it in attendee lists.
9. **Admin console**: Meetings page with three tabs: Bots (send form, upcoming/live with Pause/Resume/Leave/Cancel,
   past), Calendars (connect, rule, app, sync now, disconnect) and Settings (agent address, Slack; admin only).
   `GET /v1/meetings/bots?limit=` was added for the list.
10. **Widget**: opt-in `data-meeting-join="true"` (not for share links). The intro shows "Join my meeting instead";
    the small form is a lazy chunk, so the initial app bundle grows only by the button.

## Consequences and risks
- Meeting URLs stay encrypted at rest and never appear in logs, replies, Slack posts or `ToString()` of requests.
- `InvariantGlobalization=true`: on Linux, IANA zones are read from the image's tz database; on Windows hosts IANA
  names need ICU, which invariant mode turns off, so only `UTC` may validate there. Settings reject unknown zones, so
  the failure is visible, not silent. Whether the production image ships tz data is not verified.
- The Meetings endpoints are still not in `openapi.json` (as ADR 0024).
- Migration 0008 adds the `calendar_connections -> target_apps` foreign key `NOT VALID`: the column is new (all
  NULL) and validating would join the forced-RLS `core.target_apps` as the migrator without `app.tenant_id`. New and
  updated rows are still checked.
- Known gaps from the security review (open, accepted for now):
  - Slack workspace linking proves nothing about ownership: any tenant admin may claim a `slack_team_id` first. One
    signing secret serves all workspaces, so the signature proves only that the request came from our Slack app.
    Fix before production: link via Slack's OAuth install (`team.id` from `oauth.v2.access`).
  - The per-visitor widget quota uses a client-chosen `visitor_id`; the real bound is the Gateway per-IP daily limit.
    A per-tenant daily cap is future work. The widget body's `app_id` may name any app of the tenant.
  - The OAuth `state` is not one-time (10-minute lifetime, bound to tenant and user); manual "sync now" has no
    minimum interval.
  - A failed Slack command releases its replay-dedup entry, so Slack's retry is processed.
