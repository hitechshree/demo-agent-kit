# Blockers

## B-001 No Docker on the build machine
- Seen: 2026-12-15, task 0.1.
- `docker` is not installed; Docker Desktop needs admin rights, which the build does not have and must not obtain
  (no sudo / elevation).
- Impact: `make up`, Testcontainers integration tests, Ollama/LiveKit/Postgres-backed spikes cannot run here.
- Workaround: write compose files, migrations and integration tests; validate statically; run unit tests with fakes;
  mark container-dependent "done when" checks as unverified. Resolve with HUMAN-TODO.md items 1 or 4.

## B-002 Some container image tags could not be verified
- Seen: 2026-12-15, task 0.3.
- MinIO is no longer on Docker Hub; quay.io and ghcr.io tag listings need auth. Pinned but unverified:
  `quay.io/minio/minio:RELEASE.2025-04-22T22-12-26Z`, `quay.io/minio/mc:RELEASE.2025-04-16T18-13-26Z`,
  `ghcr.io/soluto/oidc-server-mock:0.8.6`, `ghcr.io/astral-sh/uv:0.13.15`.
- Tried: Docker Hub API (404 for minio), quay.io API and ghcr.io tags list (401).
- Next: on a machine with Docker, `docker pull` each; replace any that fail (ADR 0007).
