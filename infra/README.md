# infra

**Purpose:** Local docker-compose, Helm charts (Phase 3), Grafana dashboards.

**How to run:** `make up`

**How to test:** `docker compose -f infra/docker-compose.yml ps` shows all healthy

**Observability (task 1.13, ADR 0022):** Grafana at http://localhost:3000 provisions the dashboards in
`grafana/dashboards` (folder "Demo Agent"); Prometheus loads `prometheus/alerts.yml`. Every metric used there is
listed in `prometheus/metrics.yaml`; `cd apps/worker && uv run pytest tests/unit/test_observability_infra.py`
validates dashboards, rules (PromQL parsed) and the catalogue.

**Alert routing (task 3.7, ADR 0029):** Prometheus sends alerts to Alertmanager (http://localhost:9093), configured
in `alertmanager/alertmanager.yml`: page -> PagerDuty + Slack, warn -> Slack, customer-visible alerts -> status page
webhook, `Watchdog` -> heartbeat. Put receiver URLs/keys as files in `run/secrets/alertmanager/` (names and
placeholders in `alertmanager/secrets.example/`); see `docs/runbooks/alert-routing.md`.
`cd apps/worker && uv run pytest tests/unit/test_alerting_infra.py` checks the configs; CI job `alerting` runs
`amtool` and `promtool`.
