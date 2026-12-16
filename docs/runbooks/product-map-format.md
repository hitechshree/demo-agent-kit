# Product map import/export format (v1)

**Purpose:** one JSON document describes everything the agent knows about a target app's UI: pages, navigation,
features and talking points, forbidden rules, playbooks, sample data and login hints. Import it to create the next
draft map version of an app; export any version to get the same format back (round trip). Decision record: ADR 0021.

- Contract (JSON Schema, draft 2020-12): `packages/contracts/schemas/api/product_map_import.json`. `make contracts`
  copies it into Core.Api (`src/DemoAgent.Core.Api/Contracts/product_map_import.schema.json`), which validates every
  import against it at runtime. Never edit the copy.
- Worked example: the fixture app seed, `apps/control-plane/src/DemoAgent.Core.Api/Seed/fixture-app.seed.json`.

## Endpoints
| Method | Path | Role | Result |
| --- | --- | --- | --- |
| POST | `/v1/apps/{app_id}/maps/import` | editor, admin, owner | `201` `{ "map": <GET maps/{version} body>, "report": {...} }`, `Location` and `ETag` of the new draft |
| GET | `/v1/apps/{app_id}/maps/{version}/export` | viewer and up | `200` the document below |

```bash
# Export v1, edit, import as the next draft, then publish (admin).
curl -H "Authorization: Bearer $TOKEN" https://api.<domain>/v1/apps/$APP/maps/1/export > map.json
curl -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data-binary @map.json \
     https://api.<domain>/v1/apps/$APP/maps/import
curl -X POST -H "Authorization: Bearer $TOKEN" https://api.<domain>/v1/apps/$APP/maps/2/publish
```

`report` = `{ pages, features, playbooks_created, playbooks_updated, playbooks_unchanged, playbooks_unpublished,
forbidden_rules_added, forbidden_rules_existing }`.

## Document
| Field | Required | Meaning |
| --- | --- | --- |
| `format_version` | yes | Always `1`. |
| `app` | no | `{name, base_url, url_allowlist}` of the exported app. **Ignored on import** (app settings change through `/v1/apps`). |
| `notes` | no | Notes on this version. |
| `app_summary` | no | One paragraph about the app, used in the agent's prompt. |
| `login_url_globs` | no | Absolute URL globs of the login page(s), e.g. `"{base_url}/login**"`. The worker signs in when it lands on one. |
| `home_marker` | no | Accessible name of an element on the home page after sign-in (e.g. `"Dashboard"`): proves login worked. |
| `pages[]` | yes, >= 1 | `{page_key, url_pattern, title, purpose?, reach_steps?, key_elements?, screenshot_ref?}`. `page_key` like `reports.sales` (`^[a-z0-9_]+(\.[a-z0-9_]+)*$`), unique. `url_pattern` is a path; `{id}` matches one segment. |
| `pages[].reach_steps` | no | **Navigation**: typed tool steps that reach the page from home (same step shape as playbooks). |
| `pages[].key_elements` | no | `[{role, name, note?}]` worth pointing at on the page. |
| `features[]` | no | `{name, description?, talking_points?, page_keys (>= 1, must exist), audiences?, priority 1-5 (default 3)}`; names unique. |
| `forbidden_rules[]` | no | `{kind, pattern, reason, enabled?}`; `url`: `{glob}`; `element`: any of `{role, name_regex, testid}`; `request`: `{method, url_glob}`. |
| `playbooks[]` | no | `{key, intent, trigger_phrases (>= 3), steps (1-40), params_schema?, success_check}`; `key` unique, same pattern as `page_key`. |
| `sample_data` | no | `{"name": "value"}` strings the agent may type into forms. |

Step: `{ "tool": navigate|click|type_text|select_option|scroll|hover|highlight|wait|observe, "args": {...},
"narration"?: string|null, "expect"?: null|check }`. Elements are named by ARIA role and accessible name
(`"target": {"role": "button", "name": "Save invoice"}`); `selector`, `css`, `xpath`, `script`, `javascript`, `js`,
`coordinates` and `xy` keys are rejected anywhere in a step (hard rule 1). `navigate` uses `{"page_key": ...}`, which
must exist in `pages`.

Check (`expect`, `success_check`): exactly one of `{"url_glob": "/invoices/*"}` or
`{"element": {"role": "tab", "name": "By rep", "state"?: selected|checked|expanded|visible|enabled}}`.

`{base_url}` anywhere in a string is replaced with the app's `base_url` on import, so one file works for every
environment. Export writes resolved values. Substitution happens before schema validation, so length limits apply
to the resolved strings. Documents are limited to 2 MiB.

## What an import does
1. Validates the document against the schema, then the checks the schema cannot express (unique keys and names,
   referenced pages exist, no selectors in steps, rule patterns fit their kind, a safe `name_regex` (at most 200 characters, compiles, no backreferences, no repeated group that itself repeats or alternates such as `(a+)+` or `(a|b)*`; ADR 0040), absolute login
   globs). Any failure: `400 validation_failed`, nothing written, `errors` lists **every** problem by field path:
   ```json
   { "type": "https://errors.demoagent.dev/validation_failed", "title": "Map import is invalid", "status": 400,
     "errors": { "pages[0].page_key": ["Must use lower-case letters, ..."], "features[1].page_keys": ["Unknown page_key: nowhere."] } }
   ```
2. Creates map version `latest + 1` as a **draft** (`source: import`) with the pages, features, summary, login
   hints and sample data. Live sessions keep using the published version until an admin publishes the draft.
3. Playbooks are per app and matched by `key`: new keys are created as drafts; an identical playbook is left alone
   (a published one stays published); a changed one is updated and returns to draft (a published one becomes the
   next draft version, exactly like `PUT .../playbooks/{id}`). **Playbooks are per app, not per map version, so a
   changed published playbook leaves live demos at once** until an admin publishes it again; `playbooks_unpublished`
   counts them. Playbooks missing from the document are not deleted.
4. Forbidden rules are per app. Rules the app does not have yet (same kind and pattern) are added and audit-logged
   (`forbidden_rule.create`). Adding rules needs **admin or owner**; an editor whose document would add a rule gets
   `403 forbidden` and nothing is written. Import never removes, disables or loosens a rule: use the forbidden rule
   endpoints for that.
5. Writes one `map.import` audit row. All of the above is one transaction.

Export notes: playbooks and rules are sorted by key, so exports are stable; a playbook created without a key is
exported as `playbook_<id>`, and importing that key into the same app updates that playbook. Playbooks with fewer
than 3 trigger phrases export fine but must get more before they can be imported again.

## Worker
`apps/worker/demo_agent/knowledge/map_client.py` `load_map(path, base_url)` reads this format as well as the Phase 0
worker format (detected by `format_version`). Conversion: `app.name`/`base_url`/`url_allowlist` come from `app` (else
`base_url` argument, allowlist `[base_url/**, base_url]`); `page_key` -> `key`; playbooks -> `{id: key, intent}`;
enabled rules only, with positional ids `fr-<kind>-<n>`. In production the worker gets the same data from
`GET /internal/v1/worker/session` (login hints from the session's map version, falling back to the app's legacy
`login_script`).
