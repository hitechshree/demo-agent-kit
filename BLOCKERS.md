# Blockers

## B-001 No Docker on the build machine
- Seen: 2026-12-15, task 0.1.
- `docker` is not installed; Docker Desktop needs admin rights, which the build does not have and must not obtain
  (no sudo / elevation).
- Impact: `make up`, Testcontainers integration tests, Ollama/LiveKit/Postgres-backed spikes cannot run here.
- Workaround: write compose files, migrations and integration tests; validate statically; run unit tests with fakes;
  mark container-dependent "done when" checks as unverified. Resolve with HUMAN-TODO.md items 1 or 4.
