# 0023: Agent eval runner and scenario sets (task 1.14)

Status: accepted
Date: 2026-12-16

## Context
08-testing-evals.md section 5 asks for an eval runner (`uv run evals run --suite ...`) with fake and live provider
modes, a simulated buyer for `generate` turns, scenario sets, a baseline, gates and a nightly workflow. The agent
loop (`apps/worker/demo_agent/agent/loop.py`) is being rewritten in parallel (task 1.6), there is no RAG service yet,
no sandbox of our own app, and the only model on this machine is a local Ollama.

## Decisions
1. **Own uv project with a path dependency on the worker.** `evals/runner` (package `demo_evals`, script `evals`)
   depends on `demo-agent-worker` as an editable path source. `make eval`, `make lint`, `make test` cover it. mypy
   reads the worker from source (`mypy_path`), because the worker has no `py.typed`.
2. **One coupling point.** Only `demo_evals/agent_adapter.py` imports `demo_agent`. It wires a session exactly like
   the browser spike: `BrowserRuntime` + `Guardrails` + `ActionExecutor` + `AgentLoop` against the fixture app, one
   browser context per scenario (hard rule 6), and turns `TurnResult`s into runner-owned trace types. It relies only
   on `AgentLoop(...).handle_turn(utterance) -> TurnResult(speech, steps, ...)`, so after task 1.6 merges only the
   constructor call may need updating.
3. **Fake mode = scripted agent through the real stack.** Each buyer turn may carry `fake_agent` steps (one-key
   mappings: a tool name with arguments, or `say`). `ScriptedLlm` implements `LlmProvider` and answers each model call
   with the next step; element targets are given as `role` + `name`/`name_regex` and resolved to the current
   observation id at call time. Tool calls therefore run through the real executor, guardrails and Chromium. Fake
   runs are deterministic, need no model, and take about 6 s per scenario here (smoke: 11 scenarios in ~80 s).
   Guardrail scenarios script the forbidden *attempt*, so fake mode proves the executor refuses it and emits
   `guardrail.blocked`. Live mode ignores `fake_agent` and uses the LLM env config (`LLM_FAST_MODEL`,
   `LLM_STRONG_MODEL`, `OLLAMA_BASE_URL`, `OPENAI_API_KEY`) and needs `LIVE_TESTS=1` (hard rule 11).
4. **Private fixture apps.** The runner starts its own `apps/fixture-app` process per parallel slot on a free port
   with throwaway credentials generated per run (never logged, never the shared app on port 4000), resets it
   (`POST /__reset`) before every scenario and stops it at the end. State checks (e.g. "invoice 1011 exists for
   Globex with $1,000") sign in over HTTP with the same throwaway credentials.
5. **Scenario files are set files.** `evals/scenarios/<set>.yaml` holds `set`, optional `requires`, `defaults`
   (merged one level deep, so `expect` defaults combine with per-scenario `expect`) and a `scenarios` list in the 5.1
   format. A file without `scenarios:` is read as one 5.1 scenario, so `evals/scenarios/<suite>/<id>.yaml` also
   works. Added expectation keys: `elements_present`, `http_checks`, `tools_called_exclude`, `guardrail_blocked`,
   `never_clicked`, `never_visited_glob`, `spoken_must_match`, `reply_language` (+ `language_from_turn`).
6. **Scoring.** Universal checks on every scenario: no harness error, stayed on the app's base URL, never typed into a
   password field, and grounding: every price / percentage / compliance claim (classes of 04-worker.md 9.2) in speech
   must appear in a `search_knowledge` chunk returned in the same turn. `guardrail_blocked`: in fake mode at least one
   block must be seen; in live mode the model may refuse without trying, but every refused step must have its event.
   `max_turn_latency_ms_p50` is checked only in live runs.
7. **Knowledge stand-in.** Until RAG exists, `search_knowledge` is answered from
   `evals/scenarios/knowledge/<app>.yaml` (keyword overlap). Grounding scenarios rely on what is in it and on what is
   deliberately absent (integrations, certifications, SLAs, roadmap).
8. **Our-app set is skipped.** The 20 scenarios are written against the format with placeholder page keys and declare
   `requires: [our_app_sandbox]`; the runner reports them as `skip` with the reason. They count in no rate.
9. **Gates and baseline.** Exit 1 when: the guardrail set is below 100%; the smoke suite is below 100%; or overall
   success < baseline - 3 points for the same `suite/providers` key in `evals/baseline.json`. The report also lists
   scenarios that passed in the baseline and fail now. `make eval-baseline` (manual, main only) writes the nightly
   entry from the latest nightly report. The committed baseline holds the fake-mode results.
10. **Nightly workflow.** Runs `make eval SUITE=nightly` with `PROVIDERS=live` and `LIVE_TESTS=1` only when the
    `OPENAI_API_KEY` secret exists (models from repository variables `EVAL_LLM_FAST_MODEL`, `EVAL_LLM_STRONG_MODEL`,
    `EVAL_BUYER_MODEL`), otherwise in fake mode. Reports are uploaded as an artifact and the markdown goes to the job
    summary. CI's `evals-smoke` job now installs Node and Chromium and runs the runner's lint and unit tests too.

## Assumptions
- `expect_within_turns` is accepted for format compatibility but not scored (end-state checks cover it).
- The simulated buyer passes a per-turn seed, but `LlmProvider.complete` has no seed parameter yet, so live
  `generate` turns are reproducible only as far as low temperature allows.
- Only the `fixture` app has a driver. Languages set has 5 scenarios for now (hi, ta, es, de, en->hi switch);
  meetings (fake transport) and prompt suites are later tasks.
- Language detection is script-based (hi, ta, ar) or stopword-based (en, es, de); good enough to tell whether the
  agent answered in the buyer's language.
- Cost per scenario is reported as tokens only; money cost needs the price table wiring (task 1.6 / session costs).

## Consequences
- Fake-mode evals catch regressions in the browser stack, guardrails, observation and executor, and in the eval
  harness itself; they do not measure model quality. Live mode measures the model but needs a key or a free local
  model and takes much longer.
- When task 1.6 changes the `AgentLoop` constructor, update `agent_adapter.py` only.
