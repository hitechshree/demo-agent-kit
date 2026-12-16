# 0040: Ingestion sweeper and forbidden-rule safety (B-006, B-007)

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
- B-006: a knowledge source left `ingesting` by a dead Ingestion service was never retried. Core.Api's
  `POST /v1/knowledge-sources/{id}/ingest` answers 409 for it, so only a redelivered queue message could finish it.
- B-007: forbidden-rule `name_regex` patterns from product maps ran on Python `re` in the worker, which has no
  timeout; a catastrophic pattern could stall a session.
- Security review follow-up (same task): `POST/PUT /v1/apps/{id}/forbidden-rules` only checked that `pattern` was a
  non-empty object, and the worker's `session/context.py` silently dropped rules it could not parse (fail open).

## Decisions
1. **Columns** (migration `0006_ingest_sweeper`, EF `20261216110000_IngestSweeper`; the number may change at merge):
   `knowledge.sources.ingesting_since timestamptz` (set by the job's claim, cleared on `ready`/`error`) and
   `ingest_retries int NOT NULL DEFAULT 0` (sweeper resets since the last success or manual ingest). Rows already
   `ingesting` get `ingesting_since = now()` so they are swept after the timeout. A partial index on
   `ingesting_since WHERE status = 'ingesting'` serves the sweep. Both columns are mapped in EF (Core.Api's manual
   ingest resets `ingest_retries` to 0; an edit keeps both).
2. **Sweeper** (`DemoAgent.Ingestion/Sweeping`): a hosted service runs at start and every
   `min(timeout / 2, 5 min)`. It lists up to 100 stuck sources (`ingesting` since before now - timeout, oldest first)
   through the **ops role** (`POSTGRES_OPS_CONNECTION`, BYPASSRLS), one read-only statement returning tenant and source
   ids only, as the Meetings sweeps do (ADR 0024). Every change is then made with the **app role under RLS** with the
   row's tenant: a conditional UPDATE (still `ingesting` and still older than the cutoff) that either resets to
   `pending` and increments `ingest_retries`, or, once `ingest_retries >= INGEST_STUCK_MAX_RETRIES`, sets `error`
   with "Ingestion stopped without finishing N times; check the source and ingest it again." A reset source is
   re-enqueued (`IngestKnowledgeSource` to `knowledge.ingest`, mandatory, confirms). If the publish fails, the source
   goes back to `ingesting` (already past the cutoff) and the retry is not counted, so the next sweep tries again.
   Several replicas may sweep concurrently: the conditional UPDATE lets only one of them reset a given source.
   `POSTGRES_OPS_CONNECTION` is now required by Ingestion (no silently disabled sweeper).
3. **Settings**: `INGEST_STUCK_TIMEOUT_MINUTES` (default 30, 1-1440, must exceed the 20 min job cap so a slow but
   live run is never swept) and `INGEST_STUCK_MAX_RETRIES` (default 3, 0-20). Invalid values stop the service at start.
4. **Import-time regex checks** (`Core.Api/Maps/RegexSafety.cs`): `name_regex` must be at most 200 characters (the
   schema still allows 500; accessible names are short), compile in .NET, use no backreferences, and must not repeat
   a group that itself contains a repetition or an alternation (`(a+)+`, `(a*)*`, `(a|aa)+`, `(\w+\s?){2,}`,
   counted `{n,m}` with m > 1 counts as repetition). This is deliberately strict; harmless patterns such as
   `(delete|remove)+` are refused too. Errors are the repo's RFC 9457 `validation_failed` problem with field
   `forbidden_rules[i].pattern` (import) or `pattern` (rule endpoints). **Assumption:** the brief asked for 422, but
   03-api.md defines `validation_failed` as 400 and every endpoint uses it; changing the status of one error would be
   a breaking inconsistency, so the status stays 400.
5. **Rule endpoints validate like import**: `MapImportRules.PatternProblem(kind, pattern)` is shared by import and
   `POST/PUT /v1/apps/{id}/forbidden-rules`: only the keys of the kind (element: role/name_regex/testid, at least
   one; url: glob; request: method + url_glob), non-empty strings within the schema lengths, a known method, and the
   regex checks above. Rules created earlier through the endpoint with other keys (for example `name`) are not
   migrated; the worker now refuses to start a session with them (decision 7), which surfaces them.
6. **Worker evaluation** (`browser/safe_regex.py`): `name_regex` runs on the `regex` package (pinned 2026.12.10,
   re-compatible VERSION0 syntax; `types-regex` for mypy) with `timeout=0.05` s per search. Fail closed: a pattern
   that does not compile, times out or raises anything counts as a match, so its rule blocks (role/testid still scope
   it). Logs `guardrail.regex_timeout` / `guardrail.regex_invalid` / `guardrail.regex_failed` with the rule id. A
   pattern that timed out once is remembered for the process (one session, hard rule 6) and not run again, so a bad
   rule costs one timeout, not one per element of every observation.
7. **Unparseable rules fail closed by refusing the session** (chosen over "block the whole target app"): when the
   session context holds a rule of an unknown kind, with keys that do not fit its kind, non-string or empty values, or
   a `name_regex` that does not compile, `SessionContext.product_map()` raises `InvalidRulesError` (all rules or
   none). The worker records one `guardrail.config_invalid` event per bad rule (`rule_id`, `kind`, `problem`; new
   value of the `SessionEventType` contract, regenerated for C# and Python), logs `guardrail.config_invalid`, and
   fails the session with code `GUARDRAIL_CONFIG_INVALID` before reading credentials or opening a browser. Refusing is
   simpler and clearer to the tenant than a session that can show nothing, and it can never run with a weaker rule
   set.

## Consequences
- Tests: sweeper and options unit tests (fakes), store and finder on PostgreSQL (RLS, ops role, conditional
  updates, migration up/down), regex shape and per-kind pattern unit tests, rule endpoint integration tests,
  worker tests for timeout, invalid patterns, engine failure, guardrail blocking and the refused session.
- The explorer's `rules_from_import` (worker `explore/run.py`) and the file loader `map_client.from_import_document`
  still skip malformed rules; they read import documents that Core.Api has already validated, but they are not yet
  fail closed (open question).
- Helm: the `demoagent-ingestion` secret must now contain `POSTGRES_OPS_CONNECTION`.
