# 0021: Product map import/export format v1 (task 1.9)

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
Task 1.9 asks for a map import endpoint with a documented JSON format covering pages, features, navigation, talking
points, forbidden rules, playbooks (steps, expect, success_check), sample data and the login hints the worker needs
(`login_url_globs`, `home_marker`), plus an export for round trips, and for the fixture-app seed and the worker's file
loader to use the same format. Task 1.2 had an import that took the PUT body (pages, features, notes only), and
ADR 0015 parked the login hints in `target_apps.login_script` "until the import format gives them a home".

## Decisions
1. **One JSON Schema is the contract**: `packages/contracts/schemas/api/product_map_import.json`, documented in
   `docs/runbooks/product-map-format.md`. Strict (`additionalProperties: false`) so typos fail loudly. It uses the
   `definitions` keyword rather than `$defs`: NJsonSchema (below) does not resolve `#/$defs/...`; JSON-pointer refs to
   `definitions` are equally valid in draft 2020-12 (Python `jsonschema` validates it in the worker tests).
2. **Runtime validation in Core.Api with NJsonSchema 11.6.2** (MIT, already used by the C# contracts codegen). The
   Docker build context is `apps/control-plane`, so `make contracts` (gen-csharp.sh) copies the schema to
   `Core.Api/Contracts/product_map_import.schema.json` (embedded); a unit test fails if the copy drifts. Schema errors
   and semantic errors (unique keys, references to existing pages, no selectors/scripts/coordinates in steps, rule
   patterns that fit their kind, valid regex, absolute login globs) are all collected and returned as one RFC 9457
   `validation_failed` with `errors` keyed by field path (`pages[0].page_key`). The previous FluentValidation body
   for import is replaced (breaking change to an endpoint with no client yet; the admin console is task 1.12).
3. **Map-level fields live on the map version** (migration 0003, `core.product_maps`): `app_summary`,
   `login_url_globs`, `home_marker`, `sample_data`. A draft import therefore cannot change live sessions until it is
   published. `GET /internal/v1/worker/session` keeps returning `app.login_url_globs` / `app.home_marker` (worker
   contract unchanged), now read from the session's pinned map version, falling back to `target_apps.login_script`
   for maps created before this format. It additionally returns `map.app_summary` and `map.sample_data` (additive;
   the worker's `session/context.py` ignores unknown fields today and can map them later). A draft created by PUT
   copies these fields from the latest version, because the PUT body does not carry them.
4. **Navigation** is `pages[].reach_steps` (typed tool steps from the home page, as in 02-database.md) plus
   `pages[].key_elements`; no separate top-level navigation section.
5. **Playbooks are per app and matched by a stable `key`** (new nullable column `core.playbooks.key`, unique per app
   when set). Import creates unknown keys as drafts, leaves identical ones untouched (published stays published), and
   updates changed ones with the same rule as `PUT .../playbooks/{id}` (back to draft; a published one becomes the
   next version). Because playbooks are per app, that takes a changed published playbook out of live demos at once
   (as a PUT does); the report and the `map.import` audit row count these as `playbooks_unpublished`. It never
   deletes playbooks. Export writes `playbook_<id>` for keyless playbooks, and that key
   matches the same playbook on re-import. `trigger_phrases` needs >= 3 (02-database.md comment).
6. **Forbidden rules are per app and import is additive only.** Rules whose kind + pattern the app lacks are added
   (audit `forbidden_rule.create`); existing rules are never removed, disabled or loosened by an import. Because
   editors "cannot change forbidden rules" (03-api.md section 1), import is editor+ but an import that would add a rule
   needs admin+ (`403`, nothing written). Re-importing an export of the same app is therefore fine for editors.
7. **`{base_url}` placeholder** in any string is replaced with the app's base URL on import (and by the worker's
   `load_map(path, base_url)`), so the seed file works for every environment. The `app` block is informational and
   ignored on import.
8. **The dev seed goes through the importer.** `Seed/fixture-app.seed.json` is now an import document;
   `DevSeeder` imports it inside its transaction with options `published` (map and playbooks), the fixed map id,
   rules allowed, no audit. The fixture app no longer gets a `login_script`.
9. **Worker loader**: `map_client.load_map` detects `format_version` and converts with `from_import_document`
   (Pydantic models mirror the schema; enabled rules only; positional rule ids `fr-<kind>-<n>`). The Phase 0 file
   `spikes/fixture_map.json` stays in the old format (other modules' tests use it); a unit test proves the seed in the
   new format loads to the same map.
10. **Body limit** 2 MiB for imports; exports and rule/playbook lists are sorted by content key so they are stable.

## Consequences
- `name_regex` is checked to compile in .NET (100 ms timeout); the worker evaluates it with Python `re`, which has no
  timeout. Rules are admin-only, but a ReDoS-safe evaluation in the worker guardrails is a follow-up.
- Migration `20261215182655_MapImportFormat` (SQL `0003_map_import_format_*`) touches the EF model snapshot; parallel
  migrations from other branches will conflict there and need a regenerated snapshot when merged.
- The "our application sandbox" part of task 1.9 (map and 10 playbooks for our own app) is not done: no sandbox URL,
  test account or `docs/playbooks.md` exist yet.
