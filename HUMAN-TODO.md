# Things only a person can do

1. **Run the build on a disposable VM, not this laptop.** README-AUTONOMOUS.md asks for an isolated Ubuntu VM with Docker,
   and this build was started on a Windows work laptop without Docker or admin rights. Steps: create the VM from
   README-AUTONOMOUS.md "Setup", copy this repo (with `.git`), run `python3 infra/scripts/gen_dev_secrets.py`, then
   `BUDGET_PER_RUN_USD=20 ./run-autonomous.sh` inside tmux.
2. **Add the product spec** as `docs/spec.md` (export of "AI demo agent: technical specification"). Not supplied; the
   build treats CLAUDE.md + docs/build/* as the spec.
3. **Provide the sandbox URL, test account (into the dev vault) and the top 10 demo requests** in `docs/playbooks.md`.
   Until then the fixture app (apps/fixture-app) is used as the only target app.
4. **Install Docker** (Docker Desktop needs admin on Windows) or use the VM from item 1, then `make up`.
5. **Check the per-user tools the build installed on this laptop** are acceptable under your IT policy: uv and GNU make
   (winget, user scope), Python 3.12 (uv-managed), .NET SDK 10.0.405 in `%USERPROFILE%\.dotnet10` (checksum-verified zip).
   Remove them if not; a VM per item 1 is the intended setup.
6. **Re-run Phase 0 measurements with real provider keys** once keys are added to `.env` (local-mode numbers are not
   production numbers).

7. **Run `make up` once on a Docker machine** and confirm every container is healthy within 120 s (task 0.3 check,
   unverified here). Fix any image tag listed in BLOCKERS.md B-002 that fails to pull.

8. **Re-run the browser-control bench with a frontier model key** (task 0.5 criterion ">= 8/10 tasks 3/3" was not met by
   local 3-4B models: best 5/10). Add e.g. `OPENAI_API_KEY` to `.env`, then from `apps/worker`:
   `uv run python -m demo_agent.spikes.browser_bench --models openai/<model> --runs 3` with the fixture app running
   (`node apps/fixture-app/src/main.ts`), and update docs/spikes/browser.md.
9. **Ollama was installed on this laptop** (winget, user scope) with models qwen3:4b-instruct, llama3.2:3b and qwen3:4b
   (about 7 GB in `%USERPROFILE%\.ollama`), plus Playwright's Chromium. Remove them if your IT policy requires it.
