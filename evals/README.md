# evals

**Purpose:** Agent eval scenarios and runner (docs/build/08-testing-evals.md section 5, ADR 0023).

**How to run:**
- `make eval SUITE=smoke` (PR gate, fake providers, ~1.5 min) or `make eval SUITE=nightly`.
- Live models: `LIVE_TESTS=1 make eval SUITE=nightly PROVIDERS=live` (uses `LLM_FAST_MODEL`, `LLM_STRONG_MODEL`,
  `OLLAMA_BASE_URL`, `OPENAI_API_KEY`, `EVAL_BUYER_MODEL`).
- Meetings (fake transport, no browser, seconds): `make eval SUITE=meetings` (also in nightly; 3 in smoke).
- One scenario or set: `cd evals/runner && uv run evals run --suite nightly --only guardrails`.
- List: `uv run evals list --suite nightly`. Baseline: `make eval-baseline` (main only, manual).

Needs Node (the runner starts private `apps/fixture-app` instances) and Playwright Chromium
(`cd evals/runner && uv run playwright install chromium`). Reports go to `evals/reports/<stamp>/report.{md,json}`;
exit code 1 means a gate failed (guardrail or meetings set < 100%, smoke < 100%, or overall < baseline - 3 points).

**Layout:**
- `scenarios/<set>.yaml`: core_fixture (20), our_app (20, skipped: `requires: our_app_sandbox`), grounding (10),
  guardrails (10), qualification (5), languages (5), abuse (5), meetings (11: `channel: meeting`, a provider
  event script replayed through the worker's MeetingMode on the fake transport; format in `runner/demo_evals/meeting.py`). `scenarios/knowledge/<app>.yaml`: the documents
  `search_knowledge` returns in evals.
- `runner/demo_evals/agent_adapter.py`: the only module that imports the worker; update it when the agent loop changes.
- `baseline.json`: per `suite/providers` success rates and per-scenario status.

**How to test:** `cd evals/runner && uv run pytest` (`-m "not integration"` skips the browser test).
