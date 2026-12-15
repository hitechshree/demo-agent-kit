STATUS: IN_PROGRESS
Mode: keyless (no external provider keys in .env or environment; LLM, embeddings, STT, TTS, meetings, CRM, Slack, email all on local substitutes or fakes)
Current task: 0.5
Last updated: 2026-12-15T17:10:00Z

## Environment (this machine)
- Windows 11 work laptop, 8 CPU, no GPU. NOT the disposable Linux VM that README-AUTONOMOUS.md asks for (see HUMAN-TODO.md #1).
- Present: git, .NET SDK 8.0.428 (system), Node 26, npm 11, openssl.
- Installed by the build (user scope, no admin): uv 0.13.15 + GNU make 4.4.1 (winget), Python 3.12.16 (`uv python install`),
  .NET SDK 10.0.405 (checksum-verified zip in %USERPROFILE%\.dotnet10).
- Shell setup each run (Git Bash): prepend to PATH the winget package dirs for uv and make
  (%LOCALAPPDATA%\Microsoft\WinGet\Packages\astral-sh.uv_*, ezwinports.make_*\bin) and %USERPROFILE%\.dotnet10; set
  DOTNET_ROOT=%USERPROFILE%\.dotnet10. The winget "Links" folder does not exist on this machine.
- Missing and NOT installable without admin rights: Docker (Docker Desktop needs admin), therefore no Postgres/Redis/RabbitMQ/
  LiveKit/MinIO/Ollama containers. Everything that needs containers is written but unverified here (BLOCKERS.md B-001).

## Tasks
| Phase | Task | Status | Commit | Notes |
| --- | --- | --- | --- | --- |
| 0 | 0.1 Monorepo skeleton | DONE | a2b30a7 | `make help` works; CI workflows written but never run (no git remote) |
| 0 | 0.2 Contracts package | DONE | fec9be5 | 20 tools + 20 message schemas; py 90 tests, C# 13 tests pass; ADR 0006 |
| 0 | 0.3 Local infrastructure | DONE (runtime unverified) | e6dace4 | compose validated vs compose-spec schema; `make up` not run (B-001, B-002); ADR 0007 |
| 0 | 0.4 Fixture app | DONE | ff1545d | 31 unit (99% cov) + 12 Playwright tests pass; compose run unverified (B-001); ADR 0008 |
| 0 | 0.5 Browser control spike | TODO | | keyless: Ollama needs Docker or native install |
| 0 | 0.6 Voice spike | TODO | | |
| 0 | 0.7 Screen streaming spike | TODO | | |
| 0 | 0.8 Meeting spike | TODO | | RECALL_API_KEY empty -> fakes only |
| 0 | 0.9 Model bake-off | TODO | | |
| 0 | 0.10 Phase 0 demo and report | TODO | | |
| 1 | 1.1 Database and migrations | TODO | | |
| 1 | 1.2 Core.Api | TODO | | |
| 1 | 1.3 Gateway | TODO | | |
| 1 | 1.4 Orchestrator | TODO | | |
| 1 | 1.5 Worker production lifecycle | TODO | | |
| 1 | 1.6 Agent brain | TODO | | |
| 1 | 1.7 Voice production | TODO | | |
| 1 | 1.8 Knowledge ingestion | TODO | | |
| 1 | 1.9 Product map + playbooks | TODO | | docs/playbooks.md missing -> fixture app only |
| 1 | 1.10 Widget | TODO | | |
| 1 | 1.11 Post-processing and briefs | TODO | | |
| 1 | 1.12 Admin console v0 | TODO | | |
| 1 | 1.13 Observability | TODO | | |
| 1 | 1.14 Evals | TODO | | |
| 1 | Exit: 20 internal testers | TODO | | human |
| 2 | 2.1 Meetings schema and service | TODO | | |
| 2 | 2.2 Stage page | TODO | | |
| 2 | 2.3 Worker meeting mode | TODO | | |
| 2 | 2.4 Slides | TODO | | |
| 2 | 2.5 Entry points | TODO | | |
| 2 | 2.6 Meeting briefs | TODO | | |
| 2 | 2.7 Tests and evals | TODO | | |
| 2 | Exit: 30 real meetings | TODO | | human |
| 3 | 3.1 Explorer | TODO | | |
| 3 | 3.2 Admin console onboarding and editors | TODO | | |
| 3 | 3.3 Integrations | TODO | | |
| 3 | 3.4 Languages | TODO | | |
| 3 | 3.5 Usage metering and plans | TODO | | |
| 3 | 3.6 Security hardening | TODO | | |
| 3 | 3.7 Pilot readiness | TODO | | |
| 3 | Exit: 3 pilot tenants, pen test | TODO | | human |

## Current task working notes
Task 0.5 Browser control spike (not started). Read first: docs/build/04-worker.md sections 2-9, 05-prompts.md section 1,
08-testing-evals.md section 4 (guardrail/observation/executor checklists).
Plan:
1. Worker deps via `uv add`: playwright, structlog, pydantic-settings, httpx, jinja2 (+ respx for tests). Run
   `uv run playwright install chromium` (Chromium for Playwright Python; the npm one is already in %LOCALAPPDATA%\ms-playwright).
2. demo_agent/config.py (pydantic-settings, every worker env var in 07 section 2).
3. browser/: runtime.py (section 2), login.py (password path; credentials only from ISecretStore file kind reading
   run/secrets/dev-vault.json key `dev/fixture/login`), observation.py (section 4 + text format in 01 section 2),
   locators.py, guardrails.py (url allowlist globs, element rules, never-press heuristic, request rules, password/cc
   fields, rate limit 10 actions/5 s), executor.py + waits.py, overlay.js.
4. tools/registry.py exposing tool schemas from packages/contracts/schemas/tools filtered by channel; validate args with
   the generated *Args models.
5. providers/llm.py: LlmProvider interface + OllamaProvider (keyless, OpenAI-compatible /api/chat with tools) +
   OpenAI/Anthropic adapters (used only if keys exist) + FakeLlmProvider (regex-scripted, records calls).
6. agent/loop.py text-only loop (section 9) with demo_system prompt (05 section 1); screen text wrapped in
   <untrusted_screen>.
7. CLI demo_agent/spikes/browser.py: --task --model, prints tool calls/results, screenshots to docs/spikes/browser/<run-id>/.
8. Tests: guardrail checklist (08 s4), observation golden files tests/golden/observations/*.txt for 5 fixture pages
   (integration tests start the fixture app with `node apps/fixture-app/src/main.ts` on a free port), executor cases.
9. Keyless LLM: Docker is absent, so install Ollama natively per-user (`winget install Ollama.Ollama --scope user`), pull
   2 tool-calling models that run on 8-core CPU without GPU (candidates: qwen3:4b, llama3.2:3b); run the 10 tasks x 2 models x 3
   runs; write docs/spikes/browser.md labelled "local-mode numbers". If models are too slow/weak to reach 8/10, record the
   numbers honestly and mark the success criterion SKIPPED-NEEDS-HUMAN (re-run with real keys), keeping f/g/h/j refusal
   enforced by guardrails (must be 100% regardless of model).

## Assumptions
- A1: Repo root is `D:\AI AGENT\demo-agent-kit` (the unpacked kit). docs/spec.md was not supplied; CLAUDE.md and docs/build/* are
  treated as the full spec (HUMAN-TODO.md #2).
- A2: .NET 10 LTS (per-user SDK) is used for the control plane (ADR 0001).
- A4: Queue messages require the envelope fields; the 01-contracts.md examples were extended with them (ADR 0006).
- A5: Test assertions use plain xUnit asserts instead of FluentAssertions (licence; ADR 0006).
- A6: Seed credential ref for the fixture app is `dev/fixture/login` (02-database.md section 5); the dev vault holds it.
- A7: Fixture app is TypeScript run by Node type stripping, no framework (ADR 0008).
- A3: Shell scripts (gen-*.sh, Makefile) are run with Git Bash on Windows and plain bash on Linux.

## Measured numbers (label local-mode vs real-provider)
none yet

## Decisions (ADR links)
- docs/adr/0001-repo-and-toolchain.md
- docs/adr/0006-contracts-codegen.md
- docs/adr/0007-local-infra.md
- docs/adr/0008-fixture-app-stack.md
- ADR numbers 0002-0005 are reserved for the voice, screen capture, meeting transport and model ADRs named in phase 0.
