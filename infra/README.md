# infra

**Purpose:** Local docker-compose, Helm charts (Phase 3), Grafana dashboards.

**How to run:** `make up`

**How to test:** `docker compose -f infra/docker-compose.yml ps` shows all healthy

**Observability (task 1.13, ADR 0022):** Grafana at http://localhost:3000 provisions the dashboards in
`grafana/dashboards` (folder "Demo Agent"); Prometheus loads `prometheus/alerts.yml`. Every metric used there is
listed in `prometheus/metrics.yaml`; `cd apps/worker && uv run pytest tests/unit/test_observability_infra.py`
validates dashboards, rules (PromQL parsed) and the catalogue.
