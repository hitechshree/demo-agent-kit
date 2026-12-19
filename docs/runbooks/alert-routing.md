# Runbook: on-call alert routing and the status page

Prometheus evaluates `infra/prometheus/alerts.yml` (product alerts, 07-infra-config.md section 4) and
`infra/prometheus/meta-alerts.yml` (the alerting path itself) and sends firing alerts to Alertmanager
(`infra/alertmanager/alertmanager.yml`, compose service `alertmanager`, UI http://localhost:9093). Decisions: ADR 0029.

## Routing
| Alert labels | Receivers | Delivery |
| --- | --- | --- |
| `alertname=Watchdog` | `heartbeat` | webhook every minute to an external dead man's switch |
| `status_component` set | `statuspage` (then continues) | provider-neutral webhook, grouped by component and impact |
| `notify_tenant_admins="true"` | `tenant-admins` (then continues) | drops the copy for now (tenant notifications: task 3.3) |
| `severity="page"` | `oncall-page` | PagerDuty Events v2 + Slack copy; repeat every 1 h |
| `severity="warn"` | `oncall-warn` | Slack; repeat every 12 h |
| anything else | `oncall-warn` (root) | an alert without a severity is never dropped |

| Alert | Severity | Status component / impact | Runbook |
| --- | --- | --- | --- |
| VoiceLatencyHigh | page | live-demos / degraded_performance | [provider-outage.md](provider-outage.md) |
| NoWarmWorkers | page | live-demos / partial_outage | [provider-outage.md](provider-outage.md) |
| ToolErrorSpike | warn | (internal) | [provider-outage.md](provider-outage.md) |
| LoginFailures | warn, notify tenant admins | (per tenant: never public) | [login-failed.md](login-failed.md) |
| ProviderCircuitOpen | warn | (internal: fallback serves) | [provider-outage.md](provider-outage.md) |
| BriefDelay | warn | sales-briefs / degraded_performance | [provider-outage.md](provider-outage.md) |
| MeetingJoinFailures | warn | meeting-bot / partial_outage | [provider-outage.md](provider-outage.md) |
| Watchdog | none | heartbeat only | this page |
| AlertNotificationsFailing | warn | | this page |
| AlertRuleEvaluationFailing | warn | | this page |

Every rule carries a `runbook` annotation that is put into the page/Slack text. A new alert must set `severity`
(`page` or `warn`) and `runbook`; `apps/worker/tests/unit/test_alerting_infra.py` fails otherwise, and also pins
where each alert is routed.

## Setting up receivers (once per environment)
Alertmanager reads every destination from a file, so no URL or key is in git or in `.env`. Locally the files live
in `run/secrets/alertmanager/` (gitignored, mounted read-only at `/etc/alertmanager/secrets`); in Kubernetes mount
a secret with the same file names (Helm: task 3.6). Placeholders: `infra/alertmanager/secrets.example/`.

| File | Content | Where to get it |
| --- | --- | --- |
| `pagerduty_routing_key` | Events API v2 integration key of the on-call service | PagerDuty: Service > Integrations > Events API v2 |
| `opsgenie_api_key` | API integration key (only if you use the `oncall-page-opsgenie` receiver) | Opsgenie: Teams > Integrations > API. Atlassian has announced Opsgenie's retirement; check its status before choosing it |
| `slack_webhook_url` | Slack incoming-webhook URL of the on-call channel | Slack app > Incoming Webhooks |
| `statuspage_webhook_url` | URL that receives Alertmanager webhook JSON (see below) | your status page provider or relay |
| `heartbeat_url` | ping URL of a dead man's switch (any provider that alerts when pings stop) | heartbeat/cron-monitoring service |

Create them with no trailing secrets in shell history, e.g. `read -rs v && printf '%s' "$v" > run/secrets/alertmanager/slack_webhook_url`,
mode 0600. Alertmanager reads the files at send time: no restart needed after changing one. A missing file fails only
that integration (visible in the UI and as `alertmanager_notifications_failed_total`, which fires
`AlertNotificationsFailing`). To use Opsgenie instead of PagerDuty, change `receiver: oncall-page` on the
`severity = "page"` route to `oncall-page-opsgenie` (and set `api_url: https://api.eu.opsgenie.com/` on its config
for an EU account).

Test the path after setup:
```bash
# fire a synthetic page through Alertmanager's API (resolves after 5 minutes)
curl -s -XPOST http://localhost:9093/api/v2/alerts -H 'Content-Type: application/json' -d '[{"labels":
  {"alertname":"RoutingTest","severity":"page","status_component":"live-demos","status_impact":"degraded_performance"},
  "annotations":{"summary":"Routing test, please ignore","runbook":"docs/runbooks/alert-routing.md"}}]'
```
Expect: a PagerDuty incident, a Slack message and one status page webhook call. Resolve the PagerDuty incident and,
if the status page relay applies changes automatically, check the component returns to operational.

## Status page integration (provider-neutral)
The `statuspage` receiver posts Alertmanager's standard webhook JSON (`"version": "4"`, fields `status`
(`firing`/`resolved`), `groupLabels`, `commonLabels`, `commonAnnotations`, `alerts[]`). Only alerts with a
`status_component` label reach it, grouped per component and impact, resolved notifications included. The contract
for whatever receives it:

- `commonLabels.status_component`: our public component: `live-demos` (widget and link demos), `meeting-bot`,
  `sales-briefs`. Add new ones in `alerts.yml` and in `STATUS_COMPONENTS` of the test.
- `commonLabels.status_impact`: `degraded_performance`, `partial_outage` or `major_outage` (Atlassian Statuspage's
  component statuses; map them for other providers). `status: resolved` means `operational`.
- The receiver must only change component status. Public incident text is written by the incident commander
  (alerts contain internal names and must not be published verbatim).

Pointing it at a provider:
1. **Provider accepts Alertmanager webhooks** (several incident/status tools offer an "Alertmanager" or "Prometheus"
   integration URL): put that URL in `statuspage_webhook_url` and map our components in the provider's UI.
2. **Provider has only a REST API** (e.g. Atlassian Statuspage: update a component's `status` with the page id,
   component id and an API key; Instatus and others have equivalent component endpoints, check their API docs):
   run a small relay that accepts the JSON above, maps `status_component` to the provider's component id and
   `status_impact`/`resolved` to its status values, and calls the API with the key from its own secret. Put the
   relay's URL in `statuspage_webhook_url`. The relay is not built in this repo (deliberately: it holds a public
   status-page key and belongs with Integrations' outbound webhooks, task 3.3); until it exists, use option 1 or set
   component status by hand from the Slack alert.
3. **No automation**: leave the file absent; on-call sets the status page by hand (the receiver's failures then
   raise `AlertNotificationsFailing`, so silence that alert for `integration="webhook"` if you choose this).

## Alerting-path incidents
- **Heartbeat service pages "no ping"**: Prometheus or Alertmanager is down, or the `heartbeat_url` file is wrong.
  Check `docker compose ps prometheus alertmanager` / pods, `http://localhost:9090/-/ready`,
  `http://localhost:9093/-/ready`, then the Alertmanager log for `notify` errors.
- **AlertNotificationsFailing**: look at the `integration` label and the Alertmanager log; usual causes are a missing
  or wrong secret file, a revoked Slack webhook, or the vendor being down. Pages still go out if only Slack fails.
- **AlertRuleEvaluationFailing**: a rule's PromQL fails at runtime; check Prometheus `/rules` and recent changes to
  the rule files (CI also runs `promtool check rules`).
- Silence during maintenance: Alertmanager UI > New silence (matchers e.g. `alertname="NoWarmWorkers"`), with an
  end time and a comment; never silence `Watchdog`.

## Validation
- Unit: `cd apps/worker && uv run pytest tests/unit/test_alerting_infra.py` (YAML structure, no inline secrets,
  routing table above, compose and Prometheus wiring).
- CI job `alerting` (`.github/workflows/ci.yml`): `amtool check-config`, `amtool config routes test` for the
  routing table, `promtool check config` and `promtool check rules`, in the pinned official images.
