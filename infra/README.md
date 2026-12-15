# infra

**Purpose:** Local docker-compose, Helm charts (Phase 3), Grafana dashboards.

**How to run:** `make up`

**How to test:** `docker compose -f infra/docker-compose.yml ps` shows all healthy

**Observability (task 1.13, ADR 0022):** Grafana at http://localhost:3000 provisions the dashboards in
`grafana/dashboards` (folder "Demo Agent"); Prometheus loads `prometheus/alerts.yml`. Every metric used there is
listed in `prometheus/metrics.yaml`; `cd apps/worker && uv run pytest tests/unit/test_observability_infra.py`
validates dashboards, rules (PromQL parsed) and the catalogue.

**Helm (task 3.6, ADR 0028):** `infra/helm/demo-agent` renders the control plane, worker pool (KEDA ScaledJob, or a
Deployment in `values-dev.yaml`), static front ends, the egress proxy (`infra/egress-proxy`) and default-deny
NetworkPolicies into two namespaces. Lint/render only (never installed from this repo or CI):
`helm lint --strict infra/helm/demo-agent` and
`helm template demo-agent infra/helm/demo-agent -f infra/helm/demo-agent/values-dev.yaml`.
Egress helper tests: `cd infra/egress-proxy && python -m unittest -v test_egress_allowlist`.
