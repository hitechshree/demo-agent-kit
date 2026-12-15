# Running the build fully autonomously

This setup lets Claude Code build the whole product, Phase 0 to Phase 3, without stopping to ask you anything.

## What it does by itself
- **Makes every decision.** All approvals are pre-granted in `prompts/autonomous-prompt.txt`. It writes plans and
  decisions to `PROGRESS.md` and ADRs instead of asking.
- **Generates every internal secret itself:** database passwords, LiveKit keys for the self-hosted server, JWT and
  encryption keys, webhook secrets, test logins.
- **Works with no paid API keys at all ("keyless mode").** For any missing provider key it installs a free local
  substitute: Ollama for the AI model, faster-whisper for speech-to-text, Piper for text-to-speech, and Mailpit for email.
  Meetings and CRMs are built against fakes.
- **Remembers progress across runs.** `run-autonomous.sh` relaunches Claude Code in a loop. Each run reads `PROGRESS.md`,
  continues the next task, commits, and exits. The loop ends when everything is done.
- **Writes `FINAL-REPORT.md` at the end,** listing exactly which keys to add to switch to real providers.

## What it will NOT do, and why
- **Sign up for services or create API keys** (OpenAI, Google, ElevenLabs, Deepgram, Recall.ai, HubSpot...). That needs
  your identity, accepting terms and usually a card. Add any keys you have to `.env` and it uses them automatically.
- **Search your computer for passwords or keys.** `.claude/settings.json` blocks reading `~/.ssh`, `~/.aws`, shell history
  and similar locations.
- **Deploy to the cloud, force-push, or contact real people** (emails, Slack, CRM, meeting bots).
- **Do things only humans can do:** real Zoom/Teams/Meet meetings, internal testers, native-speaker review, pen test.
  These go into `HUMAN-TODO.md` with instructions, and the build continues.

## Setup (about 30 minutes)
1. **Use a separate machine**, ideally a cloud VM (Ubuntu 24.04, 8+ CPU, 32 GB RAM, 200 GB disk; a GPU makes local models
   much faster). It should have no personal or company credentials on it. Don't run this on your work laptop.
2. Install: Docker Engine + compose plugin, Git, Node.js LTS, .NET SDK (current LTS), Python 3.12+ and uv, jq,
   and the Claude Code CLI. Log in to Claude Code once with `claude`. Run everything as a normal user, not root.
3. Create a repo folder, copy this whole kit into it (including `.claude/settings.json`), and add the spec as `docs/spec.md`.
4. Optional: create `.env` with any external keys you already have (names are in `docs/build/07-infra-config.md`).
   Without them it runs in keyless mode.
5. Start it inside `tmux` so it keeps running after you disconnect:
   ```bash
   chmod +x run-autonomous.sh
   tmux new -s build
   BUDGET_PER_RUN_USD=20 ./run-autonomous.sh
   ```
   Detach with Ctrl+B then D. Reattach with `tmux attach -t build`.

## Permission modes
- **Default: `auto`** (recommended). No prompts. A background safety check blocks risky actions such as production
  deploys, force pushes and sending secrets out. The script adds `--permission-prompts none`, so anything that would
  normally ask is simply denied and Claude Code works around it instead of waiting.
- **`MODE=bypassPermissions`** turns off almost all checks. Anthropic's docs say to use it only in isolated
  containers or VMs. The script refuses unless you create a file named `.disposable-vm`. Only do that on a throwaway VM.

## Watching progress
- `PROGRESS.md`: task table, current task, assumptions, measured numbers.
- `git log --oneline`: one commit per completed step.
- `BLOCKERS.md`: what it could not solve and what it tried.
- `HUMAN-TODO.md`: what needs a person.
- `logs/`: JSON output and cost of every run.

## Cost control
Each run is capped by `BUDGET_PER_RUN_USD` (Claude Code usage). Watch total spend in `logs/` (field `total_cost_usd`).
Paid provider usage (if you add keys) is limited by the rules in the prompt. Also set spending limits in each
provider's dashboard.

## Realistic expectations
It can produce a working codebase with tests, evals and documentation. Results measured with local substitutes won't
match production latency or quality targets, so re-run the Phase 0 measurements after adding real keys. Plan for an
engineer to review the code and `FINAL-REPORT.md` before anything reaches customers.
