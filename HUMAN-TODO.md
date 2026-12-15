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
10. **Run the in-room voice test on a machine whose firewall allows WebRTC** (the Linux VM from item 1, or this
    laptop on a Private network profile with LiveKit's UDP ports allowed, BLOCKERS.md B-003). Steps from
    `apps/worker`, with `.env` loaded: `../../infra/livekit/run-local.sh <path-to-livekit-server>`, then
    `uv run --extra local-voice python -m demo_agent.spikes.voice_agent dev`, then
    `uv run python -m demo_agent.spikes.voice_test_server` and open http://127.0.0.1:8090/ to talk to the agent with
    live captions and the latency table. Compare with the in-process numbers in docs/spikes/voice.md.
11. **Confirm the barge-in target** (BLOCKERS.md B-004): 300 ms from buyer speech, or the 0.5 s minimum
    interruption duration from 04-worker.md section 10.
12. **Voice models and tools installed on this laptop for task 0.6**: LiveKit server 1.14.0 in
    `%USERPROFILE%\.livekit` (SHA-256 checked), and about 1.3 GB of STT/TTS models in
    `%USERPROFILE%\.cache\demo-agent\models` (faster-whisper base/small, Vosk small en/hi, Piper en/hi, Kokoro int8),
    all checksum-pinned in `demo_agent/voice/models.py`, plus LiveKit's turn-detector model in the Hugging Face cache.
    Remove them if your IT policy requires it.
13. **Re-run the voice spike with vendor keys** (streaming STT such as Deepgram, a fast LLM, streaming TTS) and choose the
    production providers: in local mode the 3-4B CPU LLM alone takes several seconds to the first sentence
    (docs/spikes/voice.md), so the p50 <= 1.2 s target can only be judged with real providers.
14. **Check screen streaming end to end in a LiveKit room** (task 0.7; needs WebRTC, see item 10): run the fixture app
    with `FIXTURE_TS_OVERLAY=1`, publish the `product` track from a worker, watch it in the room next to a clock and
    confirm >= 15 fps and < 400 ms from the overlay's time to the viewer's clock. Also run
    `uv run python -m demo_agent.spikes.screen_bench --source cdp xvfb` on Linux with Xvfb and ffmpeg to measure the
    Xvfb source (docs/spikes/screen.md).
15. **Run the meeting spike against real meetings** (task 0.8) once `RECALL_API_KEY` is in `.env`: one test meeting each
    on Zoom, Microsoft Teams and Google Meet with only your own test accounts, and record time to lobby, time from
    admit to first video frame and voice reply time per platform (docs/adr/0004-meeting-transport.md). The agent's
    meeting behaviour is already checked on a fake transport.
16. **PostgreSQL 16.15 + pgvector 0.8.6 were installed on this laptop without Docker** (task 1.1): micromamba 2.10.0
    (SHA-256 checked) in `%USERPROFILE%\.demoagent-tools\micromamba-pkg`, the conda-forge environment
    `%USERPROFILE%\.demoagent-tools\pg16`, and the cluster data in `%USERPROFILE%\.demoagent-tools\pgdata`, listening
    on 127.0.0.1:5433 only. Stop it with `bash infra/scripts/local-postgres.sh stop`; delete those folders if your IT
    policy requires it.
17. **Run the database integration tests on a Docker machine once** (`make test-integration`, task 1.1): here they ran
    against the local cluster through `TEST_POSTGRES_ADMIN_CONNECTION`; the Testcontainers path
    (`pgvector/pgvector:0.8.1-pg16`) has not run.
18. **Decide two Core.Api questions** (ADR 0012, task 1.2): should viewers see visitor emails in the session list,
    and how should a tenant whose target app is only reachable on a private network be supported (production URL
    rules accept public https hosts only)?
19. **Before any cloud deployment**: configure a vault adapter (`SECRET_STORE_KIND`); Core.Api refuses the plaintext
    file secret store outside local/dev/test and needs `PUBLIC_BASE_URL` and an https OIDC authority there.
20. **Gateway (task 1.3, ADR 0013)**:
    - Run the Redis rate-limit tests once where Docker is available (`make test-integration`, test trait
      `Category=Redis`; or set `TEST_REDIS_CONNECTION=redis://host:6379/0`). This laptop has no Redis, so the shared
      limiter ran only against fakes here; the in-memory limiter and every Gateway route were tested.
    - Before any cloud deployment: set `GATEWAY_TRUSTED_PROXIES` (load balancer CIDRs or `none`) and
      `INTERNAL_TRUSTED_NETWORKS` (Gateway CIDRs); both services refuse to start without them. Add a Kubernetes
      NetworkPolicy so Core.Api, Meetings and Integrations are reachable only from the Gateway (Phase 3), and restrict
      `AllowedHosts` to the public host names.
    - Confirm the plan concurrency limits (assumed starter 2, growth 5, enterprise 20; `PLAN_CONCURRENT_SESSIONS`).
    - Make sure ingress and access logs do not record `/d/<slug>/<token>` paths: the token is a share-link secret.
21. **Orchestrator (task 1.4, ADR 0014)**:
    - Run the RabbitMQ messaging tests (`Category=RabbitMq`) and the Redis pool tests against a real Redis 7 once
      where Docker is available (`make test-integration`). Here the Redis tests ran against fakeredis 2.41.0, a Python
      stand-in started from the session scratchpad (not part of the repo), and the RabbitMQ tests did not run at all.
    - Before production: one RabbitMQ user per worker (publish only to the exchanges it needs, read only its own
      `worker.<id>` queue), a minimal env file per service instead of the shared `.env`, and TLS for PostgreSQL,
      Redis and RabbitMQ. Compose currently gives every service the whole `.env`.
    - Watch the `dead.letters` queue: messages land there when a handler fails 4 times in a row or is not valid.
22. **Worker lifecycle (task 1.5, ADR 0015)**, on a machine with Docker and WebRTC:
    - `make up`, then open the widget dev page and start a session: check that a worker goes ready, takes the
      session, signs in to the fixture app, streams the `product` track, ends when you leave, and that the session row
      gets `completed` with transcript, action log and `recording.webm` refs in MinIO (`tenants/<tenant>/sessions/...`).
    - Check `docker compose ps`: the worker container restarts after each session with a new worker id.
    - The RabbitMQ worker bus (`session/bus.py: RabbitBus`) and `LiveKitRunner` only ran against fakes here.
