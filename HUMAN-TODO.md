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
23. **Model bake-off with real models (task 0.9, ADR 0005)**: the 8/10 criterion was not met locally (best 15/30 runs,
    0/3 on real tasks a-e).
    - Add `OPENAI_API_KEY` to `.env` (other vendors need provider adapters first) and the vendor prices to
      `apps/worker/config/prices.yaml`.
    - On an idle machine, from `apps/worker`: `uv run python -m demo_agent.spikes.model_bakeoff --models <ids> --runs 3`
      with the fixture app running (`node apps/fixture-app/src/main.ts`).
    - Update `docs/adr/0005-models.md` and `docs/spikes/models.md` with the results and the chosen defaults.
24. **Stage page (task 2.2, ADR 0025)**:
    - Run the CI job `stage-visual` once (needs a GitHub remote): it writes Linux screenshot baselines and uploads them
      as the artifact `stage-screenshots`. Review the images and commit them to `apps/stage/e2e/__screenshots__/linux/`.
    - Real render check with LiveKit and a meeting bot: open `/stage/<session_id>?t=<jwt>` and confirm
      `first_frame_ms <= 2000`.
25. **Observability (task 1.13, ADR 0022)**, on a Docker machine:
    - `make up`, open Grafana at http://localhost:3000 and check the folder "Demo Agent" shows 4 dashboards.
    - Open http://localhost:9090/rules and check 7 alert rules are loaded.
    - Check the OTel collector starts with `translation_strategy` and that `assign_wait_ms_bucket` and `ready_workers`
      appear in Prometheus without unit suffixes.
    - Optional: `promtool check rules /etc/prometheus/alerts.yml` inside the Prometheus container.
26. **Post-processing and briefs (task 1.11, ADR 0019)**, on a Docker machine:
    - `make up`, run a demo session to the end, then check a row in `core.briefs` and the brief email in Mailpit at
      http://localhost:8025.
    - With a real model (`LLM_STRONG_MODEL` + key), measure p95 of `brief_delay_ms` (target <= 2 min).
    - Run the RabbitMQ-category tests (`make test-integration`).
    - Known gaps to schedule: no .NET MinIO adapter (the transcript is rebuilt from events) and no outbox for brief
      delivery.
27. **DECISION: widget bundle size budget (task 1.10, ADR 0018, BLOCKERS.md B-005).** The widget app including
    livekit-client is 154.9 KB gzipped; the spec (06-frontend.md 1.2) says 150 KB. livekit-client 2.26.3 alone is about
    148 KB gzipped, and it loads only after the visitor presses Start (the loader is 2.3 KB). CI currently warns above
    150 KB and fails above 160 KB (`apps/widget/size-budget.json`). Choose one:
    - **Option A: accept 160 KB** as the app budget. Update 06-frontend.md 1.2 and ADR 0018, and set `specAppTotal`
      to 163840 in `apps/widget/size-budget.json` so the warning stops.
    - **Option B: keep 150 KB** and require a lighter transport (trimmed or replaced LiveKit client). This is new work
      for a follow-up task; until then the CI gate stays at 160 KB.
28. **Widget in-room check (task 1.10, ADR 0018)**, on a machine with Docker and WebRTC (BLOCKERS.md B-003):
    - `make up` with LiveKit, add `http://localhost:5173` to the DevSeeder widget origins, then
      `cd apps/widget && npm run dev` (set `WIDGET_DEV_APP_ID` and `WIDGET_DEV_API_ORIGIN`).
    - Verify video, audio, captions, chat, mute, and that End sends `buyer_left`.
    - Make sure the CDN or Gateway serving `/widget/v1/*.js` sends `Access-Control-Allow-Origin`.
    - Run the browser matrix and screen-reader checks from 08-testing-evals.md.
29. **Admin console (task 1.12, ADR 0020)**, on a Docker machine:
    - First fix the issuer mismatch: the browser gets tokens from http://localhost:8081 while Core.Api expects
      `OIDC_AUTHORITY=http://fake-idp:8081` (for example a hosts entry for `fake-idp`, or one issuer URL for both).
    - `docker compose -f infra/docker-compose.yml --env-file .env --profile frontend up admin-console fake-idp gateway core-api`,
      open http://localhost:4200 and sign in as `admin@local.test`.
    - Optional: enable refresh tokens on the fake IdP client for silent renew.
    - Not built in v0 (schedule later): briefs/recording links, per-turn prompt version, cost column, live thumbnail,
      flag turn, re-send brief, delete session, knowledge search tester, voice preview, i18n extraction.
30. **Evals (task 1.14, ADR 0023)**:
    - Add the repository secret `OPENAI_API_KEY` (and optionally the repository variables `EVAL_LLM_FAST_MODEL`,
      `EVAL_LLM_STRONG_MODEL`, `EVAL_BUYER_MODEL`) so the nightly workflow can run evals in live mode.
    - After the first live nightly run, run `make eval-baseline` on `main` to record the nightly/live baseline in
      `evals/baseline.json`, review and commit it.
    - The `our_app` scenarios need our app's sandbox and its product map (capability `our_app_sandbox`); they are
      skipped until item 31 is done.
31. **Our app's product map and playbooks (task 1.9, ADR 0021)**: task item 2 was skipped (only the fixture app exists).
    - Put our app's sandbox URL and a test account into the dev vault.
    - Write the top-10 demo requests in `docs/playbooks.md`.
    - Author an import document in format v1 and `POST /v1/apps/{id}/maps/import`.
32. **Knowledge ingestion (task 1.8, ADR 0017)**, on a Docker machine:
    - Pull `bge-m3` into the compose Ollama (`ollama pull bge-m3`).
    - Run the RabbitMQ-category tests (`make test-integration`) and `docker compose up ingestion`; ingest a URL, a
      sitemap and a file and check `knowledge.chunks` and search results.
    - Whenever `EMBEDDING_MODEL` changes, re-ingest every source.
    - Outside dev a MinIO/S3 object-store adapter is needed (only the file store exists).
33. **Meetings service (task 2.1, ADR 0024)**:
    - Get a Recall.ai key and set `RECALL_API_KEY`, `RECALL_REGION`, `RECALL_WEBHOOK_SECRET`; point the Recall webhook
      at `https://<public host>/v1/hooks/meeting-provider`.
    - Verify the bot request, `leave_call`, status payloads and webhook signatures on Zoom, Teams and Meet, with the
      lobby on and off.
    - On Docker, check the meetings container can write `run/secrets/dev-vault.json` (now a read-write mount).
34. **Agent brain (task 1.6, ADR 0016)**: with a real LLM key, run `make eval SUITE=smoke` and the 0.9 bake-off
    (`uv run python -m demo_agent.spikes.model_bakeoff --models <ids> --runs 3`) and check the playbook match rate and
    speech-filter false positives on real answers. Known gaps: spelled-number parsing is English only (no lakh/crore).
35. **Meeting briefs (task 2.6, ADR 0035)**:
    - Reload the RabbitMQ definitions (new queue `meeting.state.postprocessing`).
    - On live Zoom, Teams and Meet: leave the bot in the lobby past `WAITING_ROOM_TIMEOUT_MIN`, kick it once from the
      lobby and once from the call, and check each brief's outcome.
36. **Pilot readiness (task 3.7, ADR 0029)**:
    - On Docker, `make up`, check Alertmanager is healthy on http://localhost:9093 and fire a synthetic alert
      (`docs/runbooks/alert-routing.md`).
    - Choose the pager (e.g. PagerDuty) and the status page provider; put the routing key, Slack webhook, status page
      URL and heartbeat URL as files in `run/secrets/alertmanager/` and run the routing test.
    - Confirm the CI `alerting` job passes; decide automatic vs manual status-page updates.
37. **Security hardening (task 3.6, ADR 0028)**, before any cluster install of `infra/helm/demo-agent`:
    - Install KEDA, the CSI secrets driver with the vault objects, and a NetworkPolicy-enforcing CNI; set up the image
      registry and build the egress-proxy image; put real CIDRs into `externalServices`.
    - Check the Chromium sandbox works under PodSecurity `restricted`.
    - Choose a CAPTCHA provider (adapter for `ICaptchaVerifier` needed; the widget CAPTCHA UI is not built).
    - Decide the worker workload kind (BLOCKERS B-008).
38. **Explorer (task 3.1, ADR 0031)**:
    - Our-app throughput test: needs the sandbox URL and a test account (see item 31).
    - With a real model key, check the explorer prompts (`EXPLORE_USE_LLM=true`).
    - On RabbitMQ/Docker, finish and verify the explore job hand-off.
39. **Voice production (task 1.7, ADR 0030)**, with a dev LiveKit server and the widget on the fixture app:
    - In-room check: captions and speech, filler on a slow answer, barge-in, chat answered spoken + as text, muted ->
      text only, Hindi language picker, turn latency metrics in Grafana.
    - Kill the Chromium renderer during a session: the agent says "One moment, reloading" and returns to the last page,
      still signed in.
40. **Slides (task 2.4, ADR 0032)**, on Docker:
    - `docker compose build ingestion` and `up ingestion core-api gateway`; upload a PPTX and a PDF, check the deck
      reaches `ready` and `/v1/slides/...` PNGs load through the Gateway.
    - Set a real `SLIDE_URL_SIGNING_KEY` (at least 32 bytes) outside dev.
    - After 2.3 is merged, check `present_slides` in a live meeting.
41. **Ops role isolation (security review of main c51f0c9, MEDIUM 5)**: in the deployment config (Helm secrets), check
    the ops role used for the `tenants.widget_key` lookup has its own connection string, reachable only by the
    widget-key resolver and not shared with the app role (BLOCKERS B-014).
42. **Sarvam control-plane adapters (ADR 0037)**:
    - Decide whether the Sarvam document page cap stays one value for all tenants (`SARVAM_DOC_MONTHLY_PAGE_CAP`,
      default 1000 pages per tenant per month, about ₹0.50 per page) or needs a per-tenant override (e.g. on
      `core.tenants`).
    - Before sending real customer data to Sarvam, check Sarvam's data retention and training-use policy (and a DPA if
      needed). This covers uploaded documents (`DOC_PARSER_PROVIDER=sarvam`; kept 8 days, training policy not
      confirmed) and, with the worker adapters (ADR 0036), buyer audio, transcripts, prompts with screen observations
      and knowledge text. Until then use Sarvam only with test data, not real customer sessions.
    - Before switching embeddings to Sarvam (`EMBEDDING_MODEL=sarvam/embeddinggemma-2`), set `EMBEDDING_DIM=768` for the
      worker, Core.Api and Ingestion together and re-ingest every knowledge source.
43. **Sarvam worker adapters (ADR 0036)**:
    - Approve the CLAUDE.md section 4 stack-table change ("LLM access" adds Sarvam AI and any OpenAI-compatible
      endpoint `compat/<model>`) and update the table yourself.
    - Check the assumed STT/TTS API shapes against docs.sarvam.ai (STT REST multipart and response fields, STT
      WebSocket query and messages, TTS stream fields and PCM16 body, `stream_options.include_usage` on chat).
    - Run the worker live tests (uses Sarvam credits): `cd apps/worker && LIVE_TESTS=1 uv run pytest tests/live/test_sarvam_live.py`.
    - Replace the assumed rate 1 USD = 85 INR in `apps/worker/config/prices.yaml` (sarvam-105b) with the real rate or
      a decided billing rate; add a price for `sarvam-105b-conversations` once published.
    - Run the 0.9 bake-off with `sarvam/sarvam-105b` (and `-conversations`) to choose the production model:
      `uv run python -m demo_agent.spikes.model_bakeoff --models sarvam/sarvam-105b --runs 3`; data policy first
      (item 42).
44. **Worker meeting mode (task 2.3, ADR 0038)**, needs real Recall.ai keys (item 33) and the meeting relay (not built yet,
    BLOCKERS B-015):
    - Run one live meeting end to end: the disclosure is posted on join; `pause`, `resume`, `stop recording` and `leave`
      take effect within 1 s, both by voice and through the admin API; opening slides are shown; the shared screen is
      readable at the configured zoom.
    - Confirm the assumption that the bot's participant id equals `meeting_bot_id`.
    - Run `listen_for_meeting_commands` against a real RabbitMQ (RabbitMq-category tests on Docker).
45. **Meeting entry points (task 2.5, ADR 0034)**:
    - Create the Google and Microsoft calendar OAuth apps and set their client id/secret env vars (see
      `.env.example`); redirect URI `<ADMIN_CONSOLE_URL>/meetings/calendar/callback`.
    - Create the Slack app with the slash command `/demo-agent` -> `<gateway>/v1/hooks/slack/commands` and set its
      signing secret. Before production, replace team-id linking with a Slack OAuth install (ADR 0034 gap).
    - Do one manual end-to-end join per entry point (Slack command, calendar auto-join, widget "Join my meeting
      instead", admin console send form) against a real meeting (needs item 33's Recall keys).
    - In the production image, check time-zone validation still works with `InvariantGlobalization` enabled.
46. **Integrations (task 3.3, ADR 0026)**:
    - Create HubSpot, Salesforce and Zoho OAuth apps; set `*_CLIENT_ID` / `*_CLIENT_SECRET`, `SALESFORCE_LOGIN_URL`,
      `ZOHO_ACCOUNTS_URL` and `CRM_CONNECTORS=live`; then do a live install, sync and note against sandbox accounts.
    - Freshsales: create the custom fields `cf_demoagent_lead_score` and `cf_demoagent_next_step` and set the API key.
    - Salesforce: grant field-level security on the `DemoAgent_*__c` fields (or decide to ship a permission set).
    - On Docker, `docker compose up` the integrations service and check its secret-store mount.
    - Decide whether to build admin console screens for integrations, webhooks and the delivery log (the task brief
      lists a delivery-log UI; not built, BLOCKERS B-017).
47. **Admin console onboarding and editors (task 3.2, ADR 0033)**, decisions:
    - Should visitor emails be masked in the leads list (viewer and up) and in the link prefill (editor and up)?
    - Should admins see full actor emails in the audit log?
    - ADR 0033 open questions: is onboarding time-to-live measured in calendar days or working hours (a human-entered
      log may be needed), and is the widget step done as soon as an origin is allowed?
48. **Languages (task 3.4, ADR 0039)**:
    - Native-speaker review of the 25 non-English files in `apps/worker/demo_agent/i18n/lines/` and the 25 in
      `evals/scenarios/languages/`; lowest confidence: Bodo, Kashmiri, Manipuri (Meetei Mayek) and Santali.
    - Decide whether a tenant's `disclosure_text` replaces the default meeting disclosure or is appended to it (the dev
      seed text no longer mentions "stop recording").
    - Choose a paid cloud TTS/STT provider for the languages without a local model (BLOCKERS B-019).
49. **Usage metering and plans (task 3.5, ADR 0027)**:
    - Confirm the plan allowances (assumptions in ADR 0027): starter 300, growth 1500, enterprise 10000, internal 1000
      minutes per month.
    - Decide the overage policy: today usage over the allowance with the hard stop off is allowed, exported in the
      billing CSV and not priced.
    - Acknowledge that exports for old months list only retained sessions (the monthly totals are kept).
    - Set `PLAN_MINUTES_ALLOWANCE` identically for Core.Api, PostProcessing and Meetings, and add it to the Helm chart
      (`infra/helm/demo-agent`, not there yet).
    - On a Docker machine, verify real SMTP delivery of the usage-alert emails.
50. **Meeting tests and evals / Phase 2 exit (task 2.7, ADR 0040)**, needs the Recall key (item 33) and the meeting relay
    (BLOCKERS B-015):
    - Hold 30 real meetings (10 each on Zoom, Teams and Meet) with a sales rep present.
    - From Grafana dashboard 5: meeting voice response p50 <= 1.8 s.
    - Review the recordings: wrong interruptions < 5%; the disclosure was posted in 100% of real meetings.
    - Per platform run `cd apps/worker && LIVE_TESTS=1 uv run pytest -m live tests/live/test_meetings_live.py -s`
      (steps in `docs/runbooks/meetings-live-tests.md`).
    - Add `promtool check rules` and `amtool check-config` steps to CI (not installed locally).
51. **Tenant and user admin API (follow-up, ADR 0041)**:
    - Configure the login provider so only operators get the claim `ops_role=ops`, and admin console tokens carry the
      `email` claim.
    - With Docker and Mailpit, run one end-to-end test login, one test playbook job and one user invitation email.
    - Decide whether removing a user should also revoke their sessions at the login provider.
52. **Review fixes (follow-up, ADR 0046)**: with a real model key, rerun the brief prompt evals for prompt versions v3
    and v4 (untrusted session text wrapped) and compare brief quality with v2.
53. **Explorer hand-off (follow-up, ADR 0043)**: review ADR 0043; then run one real explore job end to end with Docker
    (`docker compose up explorer` with `ORCHESTRATOR_URL` and `WORKER_TOKEN_SIGNING_KEY` set) and check progress,
    screenshots in the object store and the draft map.
54. **Object store and retention (follow-up, ADR 0042)**: with Docker running MinIO, run the live object-store test
    (`LIVE_TESTS=1`, `Storage/LiveMinioTests.cs`) and check visitor deletion removes the session artefacts.
55. **Config audit and CAPTCHA (follow-up, ADR 0045)**: choose a CAPTCHA provider and put its site and secret keys in
    the secret store; until a real verifier is configured the CAPTCHA check fails closed (challenged visitors cannot
    start a session).
56. **Egress proxy (follow-up, ADR 0044)**: run Squid end to end in Docker or a cluster (allowlisted host OK, other host
    403, bad or revoked token 407); check worker-pod provider calls and test-job httpx calls (they get 407 today, ADR
    0044 open items); give explore workers an egress grant; decide whether the per-session proxy token should come
    from ISecretStore (today the Orchestrator generates it and sends it in AssignSession).
