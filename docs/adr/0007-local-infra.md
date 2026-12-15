# 0007: Local infrastructure (docker compose)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-15

## Decision
- Versions follow the stack in CLAUDE.md (Postgres 16 + pgvector, Redis 7, RabbitMQ 3.13) even where newer majors
  exist; exact tags were checked against Docker Hub on 2026-12-15:
  `pgvector/pgvector:0.8.1-pg16`, `redis:7.4.7-alpine`, `rabbitmq:3.13.7-management`, `livekit/livekit-server:v1.13.11`,
  `otel/opentelemetry-collector-contrib:0.167.0`, `grafana/tempo:2.10.11`, `grafana/loki:3.7.1`,
  `prom/prometheus:v3.13.7`, `grafana/grafana:13.1.12`, `axllent/mailpit:v1.35.1`, `ollama/ollama:0.40.22`.
- **Unverified tags** (registry listing needs auth or the Docker Hub repo is gone): `quay.io/minio/minio:RELEASE.2025-04-22T22-12-26Z`,
  `quay.io/minio/mc:RELEASE.2025-04-16T18-13-26Z`, `ghcr.io/soluto/oidc-server-mock:0.8.6`, `ghcr.io/astral-sh/uv:0.13.15`
  (BLOCKERS.md B-002). MinIO no longer publishes to Docker Hub; if quay tags fail, switch the object store to another
  S3-compatible server behind `IObjectStore` and record it here.
- Added beyond 07-infra-config.md: `mailpit` (SMTP_URL default), `ollama` (keyless LLM/embeddings, autonomous-prompt C3),
  `minio-init` (bucket job).
- Secrets: every password comes from `.env` (generated); the Postgres init script reads them from container env.
  Fake IdP seed users are defined inline in compose with `FAKE_IDP_USER_PASSWORD`.
- Front-end apps are behind the `frontend` compose profile until they exist.
- RabbitMQ queues are quorum queues bound to exchange `demo.sessions`; per-worker queues `worker.<worker_id>` are
  declared by workers at runtime (they are ephemeral by design).
- Control-plane services share one Dockerfile (`--build-arg SERVICE=...`); health at `/health/live` and `/health/ready`.

## Consequences
- `make up` was not executed on the build machine (no Docker, BLOCKERS.md B-001). The compose file is validated against
  the compose-spec JSON schema and all config files parse; runtime health within 120 s is unverified.
