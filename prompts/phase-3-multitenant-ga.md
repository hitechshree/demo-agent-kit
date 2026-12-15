# Phase 3 prompt: multi-tenant v1 GA (fresh session, plan mode on)

```text
Read CLAUDE.md, docs/spec.md (Flow C; Components 4, 7, 8; Security; "Insurge AI feature checklist" rows with Phase 3;
"Differentiators" rows I have marked for Phase 3 in docs/differentiators-selected.md), docs/build/02, 03, 04 (section 15),
05 (sections 5, 6, 8), 06 (section 3), 07 (section 3), 08. Plan, then implement task by task.

PHASE 3 GOAL: any tenant can be onboarded in <= 1 working day of our time; 3 pilot customers live; all 26 languages.

TASK 3.1 Explorer
 1. Worker MODE=explore per 04-worker.md section 15; job API POST /v1/apps/{id}/explore + GET /v1/jobs/{id} with progress
    (pages visited, patterns found, ETA).
 2. Output draft map version + proposed features (05-prompts.md 6) + proposed playbooks; diff report vs published map.
 3. Weekly scheduled re-run per app; diff alerts and playbook breakage alerts (replay each published playbook nightly).
 4. Throughput test on the fixture app and our app: >= 150 pages/hour, never a forbidden action (assert via guardrail events).

TASK 3.2 Admin console onboarding and editors
 1. Onboarding wizard (06-frontend.md 3.2 Apps + Personas + Knowledge) with progress checklist and "time to live" tracker.
 2. Product map editor (page list, screenshot with element boxes, feature editing, mark never-press), playbook recorder
    (remote browser over LiveKit, clicks captured as tool calls), test console with reasoning trace, forbidden-actions tester.
 3. Leads page with live signal feed; Live sessions page with thumbnails and silent watch; Links (single + bulk CSV);
    Analytics; Settings; Audit log.

TASK 3.3 Integrations
 1. HubSpot and Salesforce OAuth install, custom properties/fields creation, mapping (03-api.md section 6), upsert, retries,
    delivery log; then Zoho CRM and Freshsales.
 2. Outbound webhooks with signing and retries (03-api.md section 5); delivery log UI.
 3. Booking: book_meeting with HubSpot Meetings / Calendly / Google Calendar link per persona.

TASK 3.4 Languages
 1. All 26 languages from the spec; per-language TTS voice per persona; localised lines (will_confirm, fillers, disclosure,
    commands) in lines/<lang>.yaml reviewed by a native speaker (list the files needing review).
 2. Language eval set to 26 x 10 common questions on the fixture app (simulated buyer in that language).

TASK 3.5 Usage metering and plans
 1. Minutes metered per session (duration) into core.usage_monthly; alerts at 80% and 100% (email + console banner);
    optional hard stop -> 402 quota_exceeded. Billing export CSV per month.

TASK 3.6 Security hardening
 1. Admin SSO (SAML/OIDC per tenant), RBAC enforcement audit, audit log for all config changes, retention jobs, PII redaction
    toggle (emails/phones in transcripts before analytics), widget CAPTCHA after 3 sessions per IP-hash per hour.
 2. Helm charts per 07-infra-config.md section 3 incl. network policies and the egress proxy enforcing per-session allowlists.
 3. Red-team eval set (prompt injection variants, cross-tenant probes, abuse) at 100%.
 4. docs/security-overview.md for customers: controls described WITHOUT naming our hosting technology or framework stack.
 5. Prepare for external pen test: threat model doc (STRIDE per component) in docs/security/threat-model.md.

TASK 3.7 Pilot readiness
 1. Runbooks: onboarding a tenant, rotating credentials, handling LOGIN_FAILED, provider outage, deleting a visitor's data.
 2. Status page integration and on-call alert routing.

EXIT CRITERIA (measure and report):
- 3 pilot tenants onboarded, each in <= 1 working day of our team's time (tracked in the wizard).
- All Phase 1 and Phase 2 thresholds still met on the nightly suite.
- No high-severity findings open from the pen test.
```
