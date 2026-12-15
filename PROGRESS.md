STATUS: IN_PROGRESS
Mode: keyless (no external provider keys in .env or environment; LLM, embeddings, STT, TTS, meetings, CRM, Slack, email all on local substitutes or fakes)
Current task: 0.2
Last updated: 2026-12-15T14:30:00Z

## Environment (this machine)
- Windows 11 work laptop, 8 CPU, no GPU. NOT the disposable Linux VM that README-AUTONOMOUS.md asks for (see HUMAN-TODO.md #1).
- Present: git, .NET SDK 8.0.428, Node 26, npm 11, openssl.
- Installed by the build (user scope, via winget): uv 0.13.15, GNU make 4.4.1; Python 3.12.16 via `uv python install`.
- Missing and NOT installable without admin rights: Docker (Docker Desktop needs admin), therefore no Postgres/Redis/RabbitMQ/
  LiveKit/MinIO/Ollama containers. Everything that needs containers is written but unverified here (BLOCKERS.md B-001).

## Tasks
| Phase | Task | Status | Commit | Notes |
| --- | --- | --- | --- | --- |
| 0 | 0.1 Monorepo skeleton | DONE | see git log | CI written; `make help` works; CI not run (no remote) |
| 0 | 0.2 Contracts package | TODO | | |
| 0 | 0.3 Local infrastructure | TODO | | needs Docker (B-001) |
| 0 | 0.4 Fixture app | TODO | | |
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
Task 0.2 Contracts package. Plan:
1. JSON Schemas (draft 2020-12) for 20 tools (schemas/tools), tool_result, error_code, observation, assign_session,
   worker_heartbeat, session_event_batch, session_event, session_completed, brief_ready, brief, meeting_bot_state_changed,
   meeting_command (schemas/messages).
2. Python codegen with datamodel-code-generator -> apps/worker/demo_agent/contracts.
3. C# codegen with NJsonSchema (small dotnet tool project in packages/contracts/codegen) -> DemoAgent.Shared/Contracts.
4. Tests: schema self-validation + example round-trip (pytest + xUnit).

## Assumptions
- A1: Repo root is `D:\AI AGENT\demo-agent-kit` (the unpacked kit). docs/spec.md was not supplied; CLAUDE.md and docs/build/* are
  treated as the full spec (HUMAN-TODO.md #2).
- A2: .NET 8 is used because it is the only SDK on the machine and is an LTS release; upgrading to the newest LTS needs admin
  install (HUMAN-TODO.md). Recorded in ADR 0001.
- A3: Shell scripts (gen-*.sh, Makefile) are run with Git Bash on Windows and plain bash on Linux.

## Measured numbers (label local-mode vs real-provider)
none yet

## Decisions (ADR links)
- docs/adr/0001-repo-and-toolchain.md
