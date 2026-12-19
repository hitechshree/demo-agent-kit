# 0027: Usage metering and plans (task 3.5)

Status: accepted
Date: 2026-12-16

## Context
Task 3.5: minutes are metered per session into `core.usage_monthly`; alerts at 80 % and 100 % by email and as a
console banner; an optional hard stop answers 402 `quota_exceeded`; a monthly billing export as CSV. The schema already
had `core.usage_monthly` (with `alert_80_sent_at` / `alert_100_sent_at`), `tenants.monthly_minutes_allowance` and
`tenants.hard_stop_at_allowance`, and Core.Api already refused widget and link sessions on a used-up allowance.

## Decisions
1. **Metering lives in PostProcessing, under RLS.** Its `SessionCompleted` handler (ADR 0019) meters the session after
   the settle wait, before the brief, and again (as a no-op) on a redelivery. One transaction as the app role with
   `app.tenant_id` set: lock the session row (`FOR UPDATE`), require status `completed` or `failed` with `ended_at`,
   set the new `core.sessions.metered_at`, and upsert `core.usage_monthly` (`ON CONFLICT (tenant_id, month) DO UPDATE`
   adding minutes, sessions, meeting minutes and cost). `metered_at` makes it idempotent per session; the row lock makes
   concurrent deliveries safe. The values come from the session row the Orchestrator wrote with bounded numbers
   (ADR 0014), never from the message. The ops role (BYPASSRLS) is not needed.
2. **Arithmetic.** A session counts in the UTC month of its `ended_at`; its minutes are `ceil(duration_s / 60)`
   (no duration = 0 minutes, still one session); meeting sessions also add to `meeting_minutes`; `cost_usd` adds the
   session's cost. Shared by Core.Api and PostProcessing in `DemoAgent.Shared.Metering.UsageMath`.
3. **Plans.** `PLAN_MINUTES_ALLOWANCE` (`plan=minutes`, both services) overrides the built-in starter 300,
   growth 1500, enterprise 10000, internal 1000. `tenants.monthly_minutes_allowance` becomes nullable: NULL = the
   plan's value, a number = the tenant's own allowance (ops-only, like the plan). Migration `0010_usage` drops the old
   default 1000 and turns rows still holding exactly 1000 into NULL.
4. **Alerts.** After metering, PostProcessing compares the month with the allowance. Each threshold is claimed with
   `UPDATE ... SET alert_N_sent_at = now() WHERE alert_N_sent_at IS NULL` before the email goes out, so it is sent at
   most once per tenant and month; crossing 80 % and 100 % with one session sends only the 100 % email and marks both.
   Recipients are the tenant's owners and admins (`core.users`, max 20). If sending fails the claim is cleared and the
   next metered session of the month retries; the failure never fails the message (briefs must not depend on the mail
   server). Without `SMTP_URL` or recipients the claim stays (the banner still shows the state). Alerts are only sent
   for the running month. Email reuses PostProcessing's `IEmailSender` (SMTP adapter, fake in tests).
5. **API.** `GET /v1/usage/current` (viewer+) keeps 03-api.md's fields and adds `plan`, `alert_level`, `hard_stop`,
   `blocked`, `sessions`, `cost_usd` and the alert timestamps (the brief named `GET /v1/usage`; 03-api.md's path wins).
   `GET /v1/usage/export?month=YYYY-MM` (admin+, which includes owner) streams `text/csv`, one row per metered session
   of that month, with app name but no visitor data; every cell goes through `Csv.Escape` (leading `= + - @ tab CR`
   prefixed with `'`). `PUT /v1/usage/settings {"hard_stop": bool}` is owner only and audit-logged
   (`usage.hard_stop_changed`); the migration grants the app role `UPDATE (hard_stop_at_allowance)` on `core.tenants`.
6. **Hard stop.** `UsageQuota.EnsureCanStartAsync` (Core.Api) answers 402 `quota_exceeded` when the hard stop is on and
   minutes used >= allowance; `POST /v1/sessions` (widget and link) calls it. The Meetings service applies the same rule
   before it inserts a meeting session (`POST /v1/meetings/bots`, the widget's "join my meeting", calendar and Slack
   entry points all go through `MeetingBotService.CreateAsync`), reading `core.tenants` and `core.usage_monthly` under
   RLS with `PlanAllowances` (so Meetings also reads `PLAN_MINUTES_ALLOWANCE`). Sessions already running, and meeting
   bots already scheduled, are not cut off.
7. **Console banner.** `da-usage-banner` in the shell reads `/v1/usage/current` once per load: nothing below 80 %,
   a status banner from 80 %, an alert banner at 100 % saying whether new demos are blocked. It hides on errors.
8. **Console usage page.** `/usage` ("Usage & billing", its own sidebar item for viewer+, placed before the admin-only
   Settings because viewers may read usage too): month, plan, minutes against the allowance (progress bar), sessions, provider cost and the alert times
   (viewer+); the hard-stop switch (enabled for owners only, reverted on an API error); a month picker with
   "Download CSV" (admin+) that fetches `/v1/usage/export` with the bearer token and saves the blob. The UI gating is
   convenience only; Core.Api enforces the roles. The banner is read once per console load, so it reflects a changed
   hard stop after the next reload.

9. **Shared row with document parsing.** `core.usage_monthly` also carries `doc_parse_pages` (Sarvam page cap, ADR 0037,
   migration 0007). Both writers upsert the same `(tenant_id, month)` row and each only adds to its own columns, so they
   never overwrite each other; demo minutes and parsed pages are separate meters (the page cap is not part of the plan
   allowance). `RedisVisitorDailyQuota` (task 2.5, widget "join my meeting" per visitor) is a rate limit, unrelated.
10. **Tenant settings.** `GET/PUT /v1/settings/tenant` (ADR 0033) report `monthly_minutes_allowance` as the effective
   allowance (the tenant's own, else its plan's), so it stays a number.

## Assumptions
- Plan minutes (starter 300, growth 1500, enterprise 10000, internal 1000) until billing defines them.
- Failed sessions that sent `SessionCompleted` (`worker_error`) are metered with their recorded duration; sessions the
  sweeper fails after a lost heartbeat (no `SessionCompleted`) are not metered.
- A session whose end the Orchestrator has not recorded when PostProcessing meters it (after the 5 s settle) is logged
  (`usage_meterings_total{outcome="notended"}`) and not metered.
- Usage over the allowance without the hard stop is allowed and shows in the export; there is no overage pricing.

## Consequences
- Migration numbering: renumbered to SQL `0010_usage` and EF `20261217000000_Usage` when merged after 0009_integrations.
- The retention job (ADR 0028) deletes sessions past `data_retention_days`; `core.usage_monthly` keeps the totals, but a
  CSV export of a month older than the retention window lists only the sessions still stored.
- Metrics: `usage_meterings_total{outcome}`, `usage_metered_minutes_total`, `usage_alerts_total{level,outcome}`.
