"""Explorer mode (04-worker.md section 15, task 3.1, ADR 0031): `MODE=explore` maps a target app.

Read-only breadth-first exploration within the app's `url_allowlist`. Every action goes through the action
executor and its guardrails (hard rules 1-3); the explorer only navigates to allowed URLs and clicks links,
tabs and menu items that pass the guardrails and the never-press heuristic. It never types and never submits.

Modules: `patterns` (URL templating, structural fingerprint), `crawler` (BFS), `summarize` (prompts of
05-prompts.md sections 5 and 6, with deterministic fallbacks), `draft` (draft map in the import format of
ADR 0021), `diff` (diff report against the published map), `replay` (nightly playbook replay), `progress`
(pages, patterns, ETA), `run` (wiring with a real browser) and `__main__` (CLI).
"""
