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
5. **Install the newest .NET LTS SDK** if your policy requires it (build currently targets .NET 8, see ADR 0001).
6. **Re-run Phase 0 measurements with real provider keys** once keys are added to `.env` (local-mode numbers are not
   production numbers).
