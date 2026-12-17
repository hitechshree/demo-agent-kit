# 0029: On-call alert routing, status page hook and pilot runbooks (task 3.7)

Status: accepted
Date: 2026-12-16

## Context
Task 3.7 asks for runbooks (tenant onboarding, credential rotation, LOGIN_FAILED, provider outage, visitor data
deletion) and for "status page integration and on-call alert routing". Prometheus had the seven alerts of
07-infra-config.md section 4 (ADR 0022) but no Alertmanager: alerts went nowhere. No status page or pager vendor
has been chosen, and we may not sign up for one.

## Decisions
1. **Alertmanager in the stack**: `prom/alertmanager:v0.35.1` (latest release when checked), compose service
   `alertmanager` on 9093, `infra/alertmanager/alertmanager.yml`; Prometheus sends to `alertmanager:9093`, scrapes it,
   and loads a second rule file `infra/prometheus/meta-alerts.yml`.
2. **Routing by labels already on the rules.** `severity="page"` -> `oncall-page` (PagerDuty Events v2 + Slack copy,
   repeat 1 h); `severity="warn"` -> `oncall-warn` (Slack, repeat 12 h); the root receiver is `oncall-warn`, so an
   alert without a severity is never dropped. `notify_tenant_admins="true"` (ADR 0022) also goes to `tenant-admins`,
   an empty receiver until Integrations can notify tenant admins (task 3.3). Opsgenie is a second, unused page
   receiver (`oncall-page-opsgenie`) selected by editing one route; we do not page both.
3. **No secret or vendor URL in config or env.** Every destination uses Alertmanager's `*_file` fields
   (`routing_key_file`, `api_key_file`, `api_url_file`, `url_file`) under `/etc/alertmanager/secrets/`, mounted
   from `run/secrets/alertmanager/` (gitignored) locally and from a secret volume in Kubernetes. Alertmanager reads
   them at send time, so missing files fail only that notification and nothing is sent anywhere by default; no new
   env vars. Placeholder files (`REPLACE_...`, `*.invalid` hosts) are in `infra/alertmanager/secrets.example/`.
   Chosen over env-substitution at container start (Alertmanager has none; a wrapper script would make the committed
   file invalid for `amtool`).
4. **Status page = provider-neutral webhook.** Rules that mean customer-visible degradation carry
   `status_component` (`live-demos`, `meeting-bot`, `sales-briefs`) and `status_impact` (`degraded_performance`,
   `partial_outage`, `major_outage`: Statuspage's component statuses, the most common vocabulary). The `statuspage`
   receiver posts Alertmanager's standard webhook JSON (v4), grouped by component and impact, resolves included, to
   whatever URL is in `statuspage_webhook_url`: a provider's Alertmanager integration, or a relay that calls the
   provider's component API. The relay is not built here: it needs a provider choice and a public-page API key, and
   outbound signed webhooks belong to Integrations (task 3.3). The hook only changes component status; incident text
   stays human-written. `LoginFailures` (per tenant), `ToolErrorSpike` and `ProviderCircuitOpen` (internal) never
   reach the status page.
5. **Meta-alerts**: `Watchdog` (always firing, routed only to `heartbeat`, a dead man's switch URL),
   `AlertNotificationsFailing` and `AlertRuleEvaluationFailing` (warn). They live in their own file because they use
   Prometheus/Alertmanager metrics, which are not in the product catalogue `metrics.yaml` (ADR 0022 test).
6. **Every rule has a `runbook` annotation** pointing at `docs/runbooks/*.md`, included in page/Slack text.
7. **Validation**: `amtool`/`promtool` are not installable through a package manager on the build machine, so a
   worker unit test (`tests/unit/test_alerting_infra.py`) parses the YAML, rejects inline secrets, re-implements
   route matching to pin where each alert goes, and checks compose/Prometheus wiring; CI job `alerting` runs
   `amtool check-config`, `amtool config routes test --verify.receivers` and `promtool check config/rules` in the
   pinned official images.
8. **Runbooks describe `main` as it is** and mark missing pieces "(not built yet: task X)". Findings recorded there:
   no tenant/user API (tenant rows via `demoagent_ops`, users via IdP claims); `test-login` answers 503;
   `LlmGuard`/`CircuitBreaker`/`reconnect`/`TtsHealth`/`with_relogin` exist but are not wired into live sessions, so
   model fallback is manual and `ProviderCircuitOpen` cannot fire yet; `delete-visitor` does not remove object-store
   artefacts (transcript, action log, recording), which the runbook covers manually.

## Assumptions
- Status components and impact names are ours to choose; the tenant-facing names on the page can differ.
- One Slack channel serves both page copies and warnings; split later with a second file if needed.
- PagerDuty is the default pager; Atlassian has announced Opsgenie's retirement, so it is only an alternative.

## Consequences
- `make up` starts Alertmanager; without secret files its UI shows alerts and notification attempts fail locally.
- A new alert must set `severity` and `runbook` (test enforced); a customer-visible one also sets the two status
  labels.
- Follow-ups: status page relay or provider choice (Needs a human), tenant-admin notifications (task 3.3), wiring the
  recovery pieces into the live session, deleting artefacts in `delete-visitor`, Helm secret volume (task 3.6).
