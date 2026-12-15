# packages/contracts

**Purpose:** JSON Schema (draft 2020-12) source of truth for every tool the LLM may call and every message,
event and brief exchanged between services (docs/build/01-contracts.md).

| Folder | Content |
| --- | --- |
| `schemas/tools/*.json` | 20 tool definitions (`$id`, `name`, `description`, `channels`, `parameters`). `_tool_definition.json` is the shape every tool file must have. |
| `schemas/messages/*.json` | ToolResult, Observation, queue messages (with `message_id`, `correlation_id`, `sent_at`, `schema_version` envelope), SessionEvent, Brief and shared enums. |
| `schemas/api/*.json` | REST API schemas (Phase 1). |
| `examples/*.json` | One example per message, taken from 01-contracts.md; used by round-trip tests in both languages. |
| `codegen/` | `bundle.py` (merges all schemas into one document), `gen-python.sh` (datamodel-code-generator -> `apps/worker/demo_agent/contracts`), `gen-csharp.sh` + `CSharpGen/` (NJsonSchema -> `DemoAgent.Shared/Contracts/Contracts.g.cs`). |

**How to run:** `make contracts` regenerates both sides. Never hand-edit generated files.

**How to test:** `make test` runs `apps/worker/tests/unit/test_contracts.py` (schema self-validation, tool shape,
example validation and Pydantic round-trip) and `DemoAgent.UnitTests/Contracts` (System.Text.Json round-trip).

Rules for editing schemas: nullable references are written `oneOf: [{"type": "null"}, {"$ref": ...}]`; give inline
enums and objects a `title` so generated types get readable names; bump `schema_version` only for breaking changes.
