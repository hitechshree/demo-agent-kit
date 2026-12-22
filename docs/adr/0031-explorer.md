# 0031: Explorer mode, explore jobs and scheduled re-runs (task 3.1)

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
Task 3.1 asks for the worker's explorer mode (04-worker.md section 15), a job API (`POST /v1/apps/{id}/explore`,
`GET /v1/jobs/{id}` with progress), a draft map with proposed features (05-prompts.md section 6) and playbooks, a diff
report against the published map, a weekly re-run with diff alerts, a nightly replay of every published playbook with
breakage alerts, and a throughput test (>= 150 pages/hour, never a forbidden action). The Orchestrator (ADR 0014) only
assigns demo sessions; there is no explore-worker pool and no job-scoped worker token.

## Decisions
1. **Worker package `demo_agent/explore/`** (a new subpackage; CLAUDE.md section 3 lists none for it): `patterns`
   (URL templating: UUIDs, numbers, long hex, prefixed and long mixed tokens become `{id}`; structural fingerprint of
   role counts and table headers), `crawler` (BFS), `summarize` (prompts), `draft`, `diff`, `replay`, `progress`, `run`
   (real browser wiring) and `__main__` (CLI). `MODE=explore` in `main.py` runs one job from `EXPLORE_JOB_FILE` and exits.
2. **Read-only by construction, every action through the executor.** The explorer navigates with the `navigate` tool
   (url) and clicks with the `click` tool, both through `ActionExecutor`, so the guardrails of 04-worker.md section 6
   run on each action (hard rules 1-3). Candidates are pre-filtered with the same `Guardrails` (`is_blocked`,
   `check_url`) so a blocked action is never attempted. It follows any element with an `href` (links, `a[role=button]`)
   except downloads and export/print/log-out links; it clicks `tab` and `menuitem` elements without `href` unless their
   name is action-like (create, save, export, ...); it never clicks plain buttons, never types and never submits.
   Search boxes are not used (the spec says "type nothing").
3. **BFS limits** (04-worker.md section 15): 300 pages / 120 min per job by default (`ExploreJob.max_pages`,
   `max_minutes`), max 2 sampled instances per URL pattern (slots are reserved at enqueue time, so the queue stays
   bounded), up to 4 in-page clicks on the first instance of a pattern. A click that changes the URL enqueues the new
   URL and navigates back. Redirects to a login URL are skipped and counted as failures.
4. **Prompts verbatim** in `prompt_templates/explorer_page_summary/v1.md` and `explorer_feature_grouping/v1.md`.
   They are excluded from a session's `prompt_version()`. Model output is data: JSON is parsed and every field is
   validated; key elements must exist on the observed page; feature page keys must be explored pages; playbook steps
   may only use `navigate {page_key}` of a literal page and `{role, name}` targets, any unknown argument (selector,
   url, coordinates, script) drops the step and the playbook. Page text sent to the grouping prompt is neutralised
   like other untrusted text. When the model is absent, down or unparsable, deterministic heuristics produce the same
   shapes (title from the first heading, one feature per top-level path section). Playbook proposals are the model's
   valid ones, filled up to 10 with deterministic navigation playbooks (`navigate` to the feature's main page, or the
   recorded click path for `{id}` pages; success check = URL glob).
5. **Draft map in the import format of ADR 0021** (`format_version: 1`), so `POST /v1/apps/{id}/maps/import`
   creates the draft version and draft playbooks with no new code. Pydantic models in `explore/models.py` mirror
   `packages/contracts/schemas/api/product_map_import.json` (copied unchanged from main, where task 1.9 added it) and a
   unit test validates a draft against the schema. The explorer proposes no forbidden rules. `reach_steps` are
   `navigate {page_key}` for the literal parent plus `click {target}`. Screenshots are stored next to the draft as
   `screens/<hash>.jpg` (`screenshot_ref`); uploading them to the object store comes with the job transport (below).
6. **Diff report** (`explore/diff.py`): pages matched by normalised URL pattern (`{customer_id}` == `{id}`), features
   by name; published playbooks that navigate to a page the explorer did not find are "at risk". The published map is
   read from the job spec in the import/export format.
7. **Control plane.** Migration `0005_explore_jobs` (renumbered from 0006 at merge; EF `20261216100000_ExploreJobs`) adds `core.jobs` (kind `explore` |
   `playbook_replay`, status, trigger `manual` | `schedule`, `progress` and `result` jsonb, draft map id) with forced
   RLS, composite tenant FKs (ADR 0011) and a partial unique index: one queued/running job per app and kind.
   `POST /v1/apps/{id}/explore` is admin+ (it drives a browser through the tenant's app, like `test-login`), answers
   `202 {job_id}` with `Location: /v1/jobs/{id}`, 409 while a job is active, and is audit-logged (`job.explore`).
   `GET /v1/jobs/{id}` is viewer+ and returns status, progress (`pages_visited`, `patterns_found`, `pages_queued`,
   `eta_seconds`, `pages_per_hour`, `max_pages`), result (report + alerts), error and timestamps.
8. **Dispatch is a documented stub.** `IExploreDispatcher` -> `PendingExploreDispatcher` logs and leaves the job
   `queued`. Wiring it needs: an explore pool in the Orchestrator (workers with `MODE=explore` registering in their own
   ready set), an `AssignExplore` message carrying the job spec, a job-scoped worker token, and a worker->Core.Api
   transport for progress/results (message or internal endpoint). `JobProgressRecorder` already applies such updates
   (allowed transitions only, clamped progress, bounded error and result, alerts computed) and is integration-tested.
   Until then an operator runs `uv run python -m demo_agent.explore --job job.json --out out/` and imports
   `out/draft_map.json`.
9. **Schedule skeleton.** `ExploreScheduleService` (Core.Api hosted service, only with `EXPLORE_SCHEDULE_ENABLED=true`)
   lists apps across tenants hourly through the ops role (as partition maintenance does; tenant ids come from the rows)
   and queues a weekly `explore` job per app with a published map and a nightly `playbook_replay` per app with
   published playbooks (`ExploreSchedule`, pure and unit-tested). Alerts (`JobAlerts`: `map_diff`, `playbook_at_risk`,
   `playbook_broken`) are stored in `jobs.result.alerts` and logged; delivery to Slack/email belongs to Integrations
   (task 3.3).
10. **Replay** uses the live `PlaybookRunner` and executor without LLM recovery (a playbook that only passes with
    recovery counts as broken). Replays of playbooks that type or select change sandbox data: run the app's reset
    after a replay job (to be wired with the dispatcher).

## Consequences
- 02-database.md section 2 names PostProcessing and Orchestrator as the ops-role users; Core.Api already uses it for
  partition maintenance (ADR 0011) and now for the scheduler's two queries (code-reviewed, parameterised).
- `run.py` converts import-format rules to guardrail rules itself (`fr-<kind>-<n>`, same as ADR 0021's loader on main);
  after merge it can call `map_client.from_import_document` instead.
- Explorer prompts were not run against a real model here (CPU-only Ollama shared with a benchmark); the throughput
  run used the heuristics (`--no-llm`), so pages/hour excludes model latency. With a fast model per new pattern the
  rate drops by roughly (patterns x summary latency).
