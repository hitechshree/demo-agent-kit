# apps/worker

**Purpose:** Python package demo_agent: one container = one demo session (browser, voice, agent loop).

**How to run:** `cd apps/worker && uv run python -m demo_agent.main`

**How to test:** `cd apps/worker && uv run pytest tests/unit`

**Explorer mode (`MODE=explore`, ADR 0031):** `demo_agent/explore/` maps a target app read-only (BFS within the
allowlist, every action through the executor and guardrails) and writes a draft map in the import format of ADR 0021
plus a diff report. Run one job by hand:
`uv run python -m demo_agent.explore --job job.json --out out/ [--no-llm] [--replay]`, then import
`out/draft_map.json` with `POST /v1/apps/{id}/maps/import`. Throughput test: `uv run pytest tests/integration/test_explore_fixture.py`.
