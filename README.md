# AI Demo Agent: Claude Code build kit

This kit turns the "AI demo agent: technical specification" into precise instructions for Claude Code.

## What's in the kit
| File | Purpose |
| --- | --- |
| `CLAUDE.md` | Permanent project rules Claude Code reads every session: glossary, repo layout, stack, 12 hard rules, conventions, definition of done |
| `docs/build/01-contracts.md` | Every agent tool with parameters and limits, tool results and error codes, observation format, queue messages, session events, brief schema |
| `docs/build/02-database.md` | Full PostgreSQL DDL, row-level security pattern, retention jobs, seed data |
| `docs/build/03-api.md` | Every REST endpoint with request/response, auth per caller, rate limits, error codes, webhooks, CRM field mapping |
| `docs/build/04-worker.md` | Worker state machine, browser runtime, login, observation algorithm, locators, guardrails, executor, screencast, agent loop pseudo-code, voice settings, meeting mode, costs, recovery, explorer |
| `docs/build/05-prompts.md` | All LLM prompts word for word (main agent, summary, meeting "addressed?" check, brief, explorer, recovery, insights) |
| `docs/build/06-frontend.md` | Widget embed and states, stage page layout, every admin console screen |
| `docs/build/07-infra-config.md` | docker-compose services, every environment variable, Kubernetes, dashboards, alerts, log fields |
| `docs/build/08-testing-evals.md` | Test commands, fakes, fixture app pages, unit test checklists, eval scenario format and required sets |
| `prompts/phase-0-spikes.md` … `phase-3-multitenant-ga.md` | One prompt per phase, broken into numbered tasks with "done when" checks |
| `prompts/daily-prompts.md` | Reusable prompts for fixes, new tools, prompt changes, onboarding, incidents |

## How to use it
1. Create an empty Git repository and copy this kit's files into it, keeping the folder structure.
2. Export the Claude Doc "AI demo agent: technical specification" as Markdown and save it as `docs/spec.md`.
3. Copy `.env.example` (Claude Code creates it in task 0.1) to `.env` and fill in the keys you have.
4. Open Claude Code in the repo. Turn on plan mode (Shift+Tab). Paste `prompts/phase-0-spikes.md`.
5. Review the plan, approve, and let it work task by task. Review each task's summary and commits.
6. When Phase 0's exit criteria pass, start a NEW Claude Code session and paste the Phase 1 prompt. Repeat for later phases.

## Things only your team can do
- Create accounts and API keys: LLM providers, speech-to-text, text-to-speech, LiveKit, Recall.ai, HubSpot/Salesforce apps, Slack app.
- Provide the sandbox URL and test account for your own application, plus the top 10 demo requests (`docs/playbooks.md`).
- Join real Zoom, Teams and Meet test meetings and admit the bot.
- Review code, approve ADRs, run the pen test, and sign off each phase's exit criteria.
- Native-speaker review of localised phrases for each language.

## Before you start
Library and model versions change quickly. The kit tells Claude Code to check and pin the latest stable versions itself.
Model choices are made from measured results in Phase 0 rather than fixed in advance.
