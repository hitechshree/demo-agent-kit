# 07: Infrastructure, configuration, observability

## 1. Local environment (`infra/docker-compose.yml`)
| Service | Image (pin exact tags at creation) | Ports | Notes |
| --- | --- | --- | --- |
| postgres | `pgvector/pgvector:pg16` | 5432 | init script creates roles and extensions (02-database.md) |
| redis | `redis:7-alpine` | 6379 | `appendonly yes` |
| rabbitmq | `rabbitmq:3.13-management` | 5672, 15672 | definitions file creates exchanges/queues |
| livekit | `livekit/livekit-server` | 7880, 7881, 50000-50100/udp | `--dev` with keys from env; `node_ip` 127.0.0.1 |
| minio | `minio/minio` | 9000, 9001 | bucket `sessions`, `knowledge`, `assets` created by init job |
| otel-collector | `otel/opentelemetry-collector-contrib` | 4317, 4318 | exports to tempo, loki, prometheus |
| tempo / loki / prometheus / grafana | official images | 3200 / 3100 / 9090 / 3000 | dashboards provisioned from `infra/grafana/dashboards` |
| alertmanager | `prom/alertmanager` | 9093 | routes Prometheus alerts (ADR 0029); receiver URLs/keys are files in `run/secrets/alertmanager/` |
| fake-idp | small OIDC server (e.g. `ghcr.io/soluto/oidc-server-mock`) | 8081 | users from 02-database.md seed |
| fixture-app | built from `apps/fixture-app` | 4000 | see 08-testing-evals.md |
| gateway, core-api, orchestrator, meetings, integrations, postprocessing, ingestion | built from `apps/control-plane` | 8080 (gateway only exposed) | each with `/health/ready` healthcheck |
| worker | built from `apps/worker` | none | `deploy.replicas: ${WARM_POOL_SIZE:-2}`; `shm_size: 1gb` |
| explorer | built from `apps/worker` | none | `MODE=explore`; `deploy.replicas: ${EXPLORE_POOL_SIZE:-1}`; `shm_size: 1gb` (ADR 0043) |
| admin-console | built, served by nginx | 4200 | |
| widget-dev | Vite dev server + demo host page | 5173 | test page that embeds the widget |
| stage | built, served by nginx behind gateway | via 8080 `/stage` | |
`make up` = `docker compose up -d --build && make migrate && make seed`. All services must be healthy within 120 s.

## 2. Environment variables (complete list; mirror in `.env.example` with comments)
### Shared
| Var | Example / default | Description |
| --- | --- | --- |
| `ENVIRONMENT` | `local` | local, dev, staging, prod |
| `REGION` | `in` | in, eu, us |
| `LOG_LEVEL` | `info` | |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://otel-collector:4317` | metrics export (OTLP gRPC); empty = no export, instruments are no-ops |
| `OTEL_METRIC_EXPORT_INTERVAL` | `5000` | ms between metric exports (OTel standard; workers live for one session, so keep it short). Other standard `OTEL_*` variables apply too |
| `POSTGRES_CONNECTION` | `Host=postgres;Database=demoagent;Username=demoagent_app;Password=...` | services only |
| `POSTGRES_MIGRATOR_CONNECTION` | `Host=postgres;Database=demoagent;Username=demoagent_migrator;Password=...` | Core.Api `migrate` only (schema owner) |
| `POSTGRES_OPS_CONNECTION` | `Host=postgres;Database=demoagent;Username=demoagent_ops;Password=...` | BYPASSRLS jobs only: session_events partitions (Core.Api), metering (PostProcessing), Orchestrator, Meetings (webhook tenant lookup, due-join/waiting-room sweeps, 24 h meeting URL deletion; ADR 0024) |
| `REDIS_URL` | `redis://redis:6379/0` | required by the Gateway (shared rate limits) and Core.Api (egress allowlists, ADR 0044) outside local/dev/test; `rediss://` for TLS. Each service should use its own Redis ACL user (`redisAcl` in the Helm values) |
| `RABBITMQ_URL` | `amqp://guest:guest@rabbitmq:5672/` | |
| `OBJECT_STORE_ENDPOINT` / `OBJECT_STORE_KEY` / `OBJECT_STORE_SECRET` | MinIO creds | S3-compatible endpoint (http(s) URL, `https` required outside local/dev/test) and access key. Empty endpoint with `OBJECT_STORE_PROVIDER=s3` = AWS S3 regional endpoint; empty key and secret = the AWS SDK default credential chain (workload identity). In Kubernetes the key/secret come from the secret store via the CSI-synced Secret (ADR 0028), never from values |
| `OBJECT_STORE_PROVIDER` | (empty) | `file` or `s3` for the .NET services (ADR 0042); empty = `s3` when `OBJECT_STORE_ENDPOINT` is set, else `file` (the worker's rule). `file` is refused outside local/dev/test |
| `OBJECT_STORE_REGION` | `us-east-1` | S3 signing region |
| `OBJECT_STORE_FORCE_PATH_STYLE` | `true` | path-style addressing (`http://host/bucket/key`), required by MinIO; `false` for virtual-hosted AWS S3 |
| `OBJECT_STORE_SESSIONS_BUCKET` | `sessions` | bucket of worker artefacts `tenants/<tenant>/sessions/<session>/...` (PostProcessing reads, retention and visitor deletion delete) |
| `OBJECT_STORE_KNOWLEDGE_BUCKET` | `knowledge` | bucket of uploaded knowledge documents (Core.Api writes, Ingestion reads) |
| `SECRET_STORE_KIND` | `file` | file, azure_kv, aws_sm |
| `SECRET_STORE_PATH` | `/run/secrets/dev-vault.json` | for `file` kind (gitignored) |
| `IP_HASH_KEY` | generated | HMAC-SHA256 key for `sessions.client_ip_hash`; without it no address hash is stored |
| `OBJECT_STORE_PATH` | `/data/objects` | file-based object store root (`OBJECT_STORE_PROVIDER=file`), local/dev/test only: knowledge uploads at the root (Core.Api writes, Ingestion reads; shared volume `objectdata` in compose), session artefacts under `<path>/sessions/` (worker writes; PostProcessing reads, Core.Api retention and visitor deletion delete) |
| `LIVEKIT_URL` / `LIVEKIT_API_KEY` / `LIVEKIT_API_SECRET` | dev values | `LIVEKIT_URL` is the address workers use |
| `LIVEKIT_PUBLIC_URL` | `LIVEKIT_URL` | LiveKit address returned to the visitor's browser |
| `PUBLIC_BASE_URL` | `http://localhost:8080` | used for links and stage URLs |
### Control plane
| Var | Default | Description |
| --- | --- | --- |
| `OIDC_AUTHORITY` / `OIDC_AUDIENCE` | fake-idp | |
| `WIDGET_RATE_LIMIT_PER_HOUR` | 10 | anonymous `POST /v1/sessions` per client address; Core.Api enforces it per instance, the Gateway (task 1.3) across instances |
| `ADMIN_RATE_LIMIT_PER_MINUTE` | 600 | Gateway: authenticated `/v1` calls per tenant and user (sliding window in Redis) |
| `WEBHOOK_RATE_LIMIT_PER_SECOND` | 100 | Gateway: inbound `/v1/hooks/<provider>` calls per provider; charged only for calls carrying the provider's signature headers (or providers without a header scheme), ADR 0046 |
| `WEBHOOK_CLIENT_RATE_LIMIT_PER_SECOND` | 50 | Gateway: webhook calls per client address (IPv6 grouped by /64) per provider, checked before the provider bucket |
| `WEBHOOK_UNSIGNED_RATE_LIMIT_PER_SECOND` | 5 | Gateway: webhook calls per provider (all addresses together) that lack the provider's signature headers; they never use the provider bucket |
| `WEBHOOK_PROVIDERS` | `meeting-provider,hubspot,salesforce,slack,google,microsoft` | providers with their own webhook bucket; any other name shares one `other` bucket |
| `WIDGET_MEETING_RATE_LIMIT_PER_DAY` | 5 | Gateway: widget "Join my meeting instead" (`POST /v1/meetings/bots` with `X-Widget-Key`) per client address per day; Meetings also allows 1 per visitor per day (ADR 0034) |
| `CLIENT_RATE_LIMIT_PER_MINUTE` | 600 | Gateway: any request per client address, before authentication (health probes excluded) |
| `VISITOR_CONCURRENT_SESSIONS` | 3 | Core.Api: open sessions per visitor email |
| `PLAN_CONCURRENT_SESSIONS` | empty | Core.Api: `plan=limit` overrides of the built-in plan limits (starter 2, growth 5, enterprise 20, internal 5); see ADR 0013 |
| `PLAN_MINUTES_ALLOWANCE` | empty | Core.Api, PostProcessing and Meetings (set all the same): `plan=minutes` overrides of the monthly minutes per plan (starter 300, growth 1500, enterprise 10000, internal 1000); a tenant's own `monthly_minutes_allowance` wins; see ADR 0027 |
| `CAPTCHA_SESSIONS_PER_HOUR` | 3 | Core.Api: widget sessions per client address hash and tenant in the last hour; from that count on, `POST /v1/sessions` needs a valid `X-Captcha-Token` or answers 429 `captcha_required`. 0 = off. Needs `IP_HASH_KEY`. Fake verifier in local/dev/test (token `fake-captcha-pass`); elsewhere every token is refused until a provider adapter exists (ADR 0028) |
| `RETENTION_JOB_ENABLED` | `false` | Core.Api: run the retention job (sessions, briefs, events and session artefacts older than the tenant's `data_retention_days`, whole session folders including screenshots, meeting rows, visitors without sessions, orphan artefact folders, meeting URLs 24 h after leaving, expired `session_events` partitions; ADR 0028, 0042). The Helm chart sets `true` |
| `RETENTION_INTERVAL_HOURS` | 24 | Core.Api: hours between retention runs (1-168) |
| `CORE_API_URL` / `MEETINGS_URL` / `INTEGRATIONS_URL` | `http://<service>:8080` | Gateway upstreams; workers read their session context from `CORE_API_URL` (internal, never through the Gateway) |
| `STAGE_URL` | `http://stage:80` | Gateway upstream for `/stage` and, unless `WIDGET_ASSETS_URL` is set, `/widget` |
| `WIDGET_ASSETS_URL` | empty | Gateway upstream for `/widget` assets (CDN or bucket) |
| `WIDGET_DEV_APP_ID` | `00000000-0000-7000-8000-000000000021` | widget dev host page only (`apps/widget`, `npm run dev`): `data-app` of the embedded widget (seeded fixture app) |
| `WIDGET_DEV_API_ORIGIN` | `http://localhost:8080` | widget dev host page only: `data-api`, the Gateway origin the widget calls |
| `GATEWAY_TRUSTED_PROXIES` | empty (dev) | CIDRs of a load balancer in front of the Gateway, or `none`; required outside local/dev/test. Without it `X-Forwarded-For` is ignored |
| `INTERNAL_TRUSTED_NETWORKS` | private ranges (dev) | the Gateway's CIDRs, whose `X-Forwarded-For` Core.Api trusts; required outside local/dev/test |
| `ASSIGN_TIMEOUT_MS` | 3000 | wait for a worker |
| `SESSION_IDLE_SECONDS` | 180 | `AssignSession.limits.idle_seconds` |
| `ORCHESTRATOR_URL` | `http://orchestrator:8080` | Core.Api: the Orchestrator's internal assignment API (sessions and explore jobs, ADR 0043); required outside local/dev/test. Without it explore jobs stay `queued` (CLI path, ADR 0031) |
| `EXPLORE_SCHEDULE_ENABLED` | `false` | Core.Api: hourly pass that queues the weekly explorer re-run and nightly playbook replay per app (ops role; ADR 0031) |
| `ORCHESTRATOR_API_TOKEN` | generated | bearer token for that API (internal secret); `WORKER_TOKEN_SIGNING_KEY` signs worker JWTs |
| `WORKER_TOKEN_SIGNING_KEY` / `RABBITMQ_URL` (Core.Api) | generated / see above | Core.Api validates worker JWTs on `/internal/v1/worker/*` and consumes `session.events`; both required outside local/dev/test (ADR 0015). Without RABBITMQ_URL, knowledge ingest answers 503 (ADR 0017) |
| `WARM_POOL_SIZE` | 2 local / 5 dev | target ready workers per region |
| `EXPLORE_POOL_SIZE` | 1 | compose replicas of the `explorer` service (`MODE=explore` workers in `workers:explore:<region>`, ADR 0043) |
| `SESSION_MAX_MINUTES_DEFAULT` | 30 | |
| `MEETING_MAX_MINUTES_DEFAULT` | 60 | |
| `HUBSPOT_CLIENT_ID` / `HUBSPOT_CLIENT_SECRET` | empty | HubSpot public app (OAuth install, ADR 0026). Client id read by Core.Api (authorize URL) and Integrations; secret by Integrations only |
| `SALESFORCE_CLIENT_ID` / `SALESFORCE_CLIENT_SECRET` | empty | Salesforce connected app (OAuth with PKCE, scopes `api refresh_token`) |
| `SALESFORCE_LOGIN_URL` | `https://login.salesforce.com` | `https://test.salesforce.com` for sandboxes, or a My Domain URL |
| `ZOHO_CLIENT_ID` / `ZOHO_CLIENT_SECRET` | empty | Zoho CRM server-based client (OAuth, offline access) |
| `ZOHO_ACCOUNTS_URL` | `https://accounts.zoho.com` | Zoho accounts server used when the callback names none (`https://accounts.zoho.eu`, `.in`, ...) |
| `CRM_CONNECTORS` | `fake` | `fake` (in-memory CRMs and token endpoint; install skips the vendor; local/dev/test only) or `live` (vendor HTTP adapters) |
| `CRM_RETRY_BASE_DELAY_MS` | 2000 | first CRM retry delay; Polly doubles it with jitter, 3 tries in all |
| `CRM_HTTP_TIMEOUT_SECONDS` | 20 | timeout (5-120) of one CRM or token-endpoint call |
| `WEBHOOK_POLL_SECONDS` | 5 | Integrations polls for due outbound webhook deliveries this often (1-300) |
| `WEBHOOK_TIMEOUT_SECONDS` | 10 | timeout (1-30) of one outbound webhook POST |
| `WEBHOOK_ALLOW_PRIVATE_TARGETS` | false | allow http and private/loopback webhook targets; honoured only in local/dev/test |
| `WAITING_ROOM_TIMEOUT_MIN` | 10 | Meetings: a bot still in the waiting room this long leaves and the requester is notified (1-120) |
| `RECALL_API_KEY` / `RECALL_REGION` / `RECALL_WEBHOOK_SECRET` | empty / `us-east-1` / empty | Meetings: without a key the fake transport is used (no real bot joins). Region picks `https://<region>.recall.ai`. The webhook secret is Recall's workspace verification secret (`whsec_...`); without it `/v1/hooks/meeting-provider` answers 503 (ADR 0024) |
| `SLACK_SIGNING_SECRET` / `SLACK_BOT_TOKEN` | empty | `/demo-agent` command: Meetings verifies `POST /v1/hooks/slack/commands` with the signing secret (v0, 5-minute window); without it the command answers 503. Status updates use the command's `response_url`, so no bot token is needed (ADR 0034) |
| `MEETING_AGENT_EMAIL_DOMAIN` | empty | Meetings: default agent address `demo@<tenant-slug>.<domain>`; inviting it to a calendar event sends the agent. Admins can set a custom address instead |
| `GOOGLE_OAUTH_CLIENT_ID` / `GOOGLE_OAUTH_CLIENT_SECRET` | empty | Meetings: Google Calendar connections (scope `calendar.events.readonly`); empty -> Google is not offered |
| `MICROSOFT_OAUTH_CLIENT_ID` / `MICROSOFT_OAUTH_CLIENT_SECRET` / `MICROSOFT_OAUTH_TENANT` | empty / empty / `common` | Meetings: Outlook connections via Microsoft Graph (`offline_access Calendars.Read`) |
| `CALENDAR_POLL_INTERVAL_MIN` / `CALENDAR_LOOKAHEAD_HOURS` | 5 / 24 | Meetings: calendar polling interval (1-60) and how far ahead events schedule bots (1-168) |
| `SMTP_URL` | `smtp://mailpit:1025` | PostProcessing brief and usage-alert emails and Core.Api user invitations (ADR 0041) (`smtp://host:port`, or `smtps://user:pass@host:port` for STARTTLS); empty disables email |
| `SMTP_FROM` | `Demo Agent <briefs@demoagent.local>` | sender of brief, usage-alert and invitation emails |
| `BRIEF_SETTLE_SECONDS` | 5 | PostProcessing waits this long (0-60) after `SessionCompleted` so the worker's last event batch is stored |
| `BRIEF_MASK_TRANSCRIPT` | true | PostProcessing masks emails and phone numbers, written or spoken ("jane at acme dot com", "nine eight seven ..."), in the transcript sent to the brief model (ADR 0046) |
| `BRIEF_LLM_TIMEOUT_SECONDS` | 60 | timeout (5-300) of one brief model call attempt; PostProcessing uses `LLM_STRONG_MODEL` (`ollama/` via `OLLAMA_BASE_URL`, `openai/` with `OPENAI_API_KEY`, or `sarvam/<model>` such as `sarvam/sarvam-105b` on Sarvam V2 chat with `SARVAM_API_KEY`, reasoning off, for briefs in Indian languages; ADR 0037) |
| `BRIEF_LLM_MAX_RETRIES` | 2 | Polly retries (0-5) of a transient brief model failure (connection, timeout, 408/429/5xx); 402 (credits exhausted) and other 4xx are not retried and the facts-only fallback brief is stored |
| `SARVAM_API_KEY` | empty | Sarvam AI key (ADR 0037, ADR 0036), used by the worker (`sarvam/<model>` LLM ids, `STT_PROVIDER`/`TTS_PROVIDER=sarvam`, `EMBEDDING_MODEL=sarvam/...`), Ingestion/Core.Api (`EMBEDDING_MODEL=sarvam/...`, `DOC_PARSER_PROVIDER=sarvam`) and PostProcessing (`LLM_STRONG_MODEL=sarvam/...`); read from the environment only, never logged |
| `SARVAM_BASE_URL` | `https://api.sarvam.ai` | https only (http allowed for a loopback mock) |
| `SARVAM_MAX_RETRIES` | 3 | Polly retries (0-10) of transient Sarvam embedding and Document AI failures; 402 is never retried |
| `DOC_PARSER_PROVIDER` | `local` | Ingestion: `local` (in-process parsers only; image uploads fail with a clear error) or `sarvam`: images (png, jpg, tiff) always, and PDFs whose local text looks like a scan or is mostly non-Latin, go to Sarvam Document AI (₹0.50/page); its Markdown feeds the usual chunker. Other formats stay local |
| `DOC_PARSER_MIN_CHARS_PER_PAGE` | 100 | PDFs with fewer locally extracted characters per page are treated as scans |
| `DOC_PARSER_NON_LATIN_PERCENT` | 30 | PDFs whose local text has at least this share of non-Latin letters go to Sarvam (Indic PDF fonts often extract garbled) |
| `SARVAM_DOC_LANGUAGE` | empty | BCP-47 code sent to Sarvam (`hi-IN`, `ta-IN`, `en-IN`, ...); empty = from the PDF text's dominant script, images use Sarvam's Indic default |
| `SARVAM_DOC_TIMEOUT_SECONDS` | 600 | longest wait (30-3600) for one parse job; status is polled from 2 s growing to 15 s |
| `SARVAM_DOC_MAX_PAGES_PER_FILE` | 100 | files with more pages are not sent (the local text is kept when there is any); PDFs are sent in 20-page jobs |
| `SARVAM_DOC_MONTHLY_PAGE_CAP` | 1000 | pages each tenant may send to Sarvam per calendar month (UTC), counted in `core.usage_monthly.doc_parse_pages`; 0 disables Sarvam parsing |
| `ADMIN_CONSOLE_URL` | `http://localhost:4200` | base of the "open in console" link in briefs (`<url>/sessions/<id>`) and in user invitation emails (ADR 0041); https required outside local/dev/test. Meetings also uses it for the calendar OAuth redirect `<url>/meetings/calendar/callback` |
| `AUTH_REQUIRE_EMAIL_VERIFIED` | `true` | `GET /v1/users/me` binds an invitation to the token's `email` only when `email_verified` is `true` (DB review M3); `false` also accepts tokens without the claim (an explicit `false` is always refused). Anything other than `false` means strict |
| `OIDC_ORIGIN` | `http://localhost:8081` | admin-console container: IdP origin allowed in the CSP `connect-src`/`form-action` (must match the OIDC authority; ADR 0045) |
| `CSP_MEDIA_ORIGINS` | (empty) | admin-console container: space-separated origins of signed recording URLs for the CSP `media-src` (ADR 0045) |
| `SLACK_WEBHOOK_HOSTS` | `hooks.slack.com` | comma list of hosts a tenant's Slack incoming-webhook URL (secret `webhook_url`) may point to |
| `IP_HASH_SALT_ROTATION` | `daily` | |
| `SLIDE_URL_SIGNING_KEY` | generated | Core.Api: HMAC-SHA256 key (at least 32 bytes) for signed, expiring `/v1/slides/...` image URLs used by the stage page (ADR 0032); required outside local/dev/test, a random per-process key otherwise |
| `SOFFICE_PATH` | `soffice` | Ingestion: LibreOffice headless binary for PPTX -> PDF deck conversion (the Ingestion image installs it; without it only PDF decks render) |
### Worker
| Var | Default | Description |
| --- | --- | --- |
| `WORKER_ID` | random per process (`w-<16 hex>`) | leave unset: a restarted container must not reuse an id (ADR 0014) |
| `BUILD_SHA` | `dev` | reported in `WorkerHeartbeat` |
| `EGRESS_PROXY_URL` | empty | Egress proxy for Chromium (ADR 0044), e.g. `http://egress-proxy.demoagent-system.svc.cluster.local:3128`. The browser authenticates as `<session_id>` with the `egress_proxy_token` from `AssignSession`. Required outside local/dev/test (session start fails with `EGRESS_PROXY_REQUIRED`); empty = direct (local dev) |
| `BROWSER_BLOCK_PRIVATE_NETWORKS` | empty (= on outside local/dev/test) | Request-route guard refusing hosts that are or resolve to private, loopback, link-local, CGNAT or ULA addresses (`guardrail.blocked`, rule `private_address`); `false` for dev clusters whose fixture app is in-cluster |
| `MODE` | `session` | session, explore |
| `LLM_FAST_MODEL` / `LLM_STRONG_MODEL` / `LLM_CLASSIFIER_MODEL` | `ollama/qwen3:4b-instruct` / `ollama/qwen3:4b-instruct` / `ollama/qwen3:1.7b` | format `provider/model-id`; local-mode defaults from ADR 0005 (production choice pending real keys) |
| `LLM_FALLBACK_MODELS` | `ollama/qwen3:1.7b` | comma list; used by circuit breaker (ADR 0005) |
| `EXPLORE_JOB_FILE` | empty | `MODE=explore`: empty = join the explore pool and take one job from the Orchestrator (ADR 0043); a path = run that job file once instead (app, forbidden rules, published map, `credential_ref`; ADR 0031) |
| `EXPLORE_OUT_DIR` | `/data/explore` | `MODE=explore`: where `draft_map.json` and `report.json` go (the job file mode also writes `progress.jsonl` and `screens/`; pool jobs upload screenshots to the object store, ADR 0043) |
| `EXPLORE_USE_LLM` | `true` | `MODE=explore`: page summaries and feature grouping with `LLM_FAST_MODEL` / `LLM_STRONG_MODEL`; `false` = heuristics only |
| `OPENAI_API_KEY` / `GOOGLE_API_KEY` / `ANTHROPIC_API_KEY` / `AZURE_OPENAI_*` | | only those used |
| `SARVAM_STT_MODE` | `rest` | `rest` (one Saaras request per VAD segment) or `realtime` (WebSocket streaming) |
| `SARVAM_TTS_SPEAKER` | (empty) | Bulbul voice name; empty = Sarvam's default |
| `LLM_OPENAI_BASE_URL` / `LLM_OPENAI_API_KEY` | (empty) | any OpenAI-compatible endpoint, used by LLM ids `compat/<model>` (Groq, OpenRouter, Gemini OpenAI endpoint); key optional |
| `EMBEDDING_MODEL` / `EMBEDDING_DIM` | `ollama/bge-m3` / 1024 | Same value for worker, Core.Api (search) and Ingestion. `ollama/<model>` (OLLAMA_BASE_URL), `openai/<model>` (OPENAI_API_KEY), `sarvam/embeddinggemma-2` (SARVAM_API_KEY, `EMBEDDING_DIM=768`, ADR 0037) or `fake/hash` (local/dev/test only; the default there when unset). DIM is the model's native size, at most 1536 (the DB column); shorter vectors are stored zero-padded, which keeps cosine distances exact (ADR 0017). Changing the model requires re-ingesting every source |
| `STT_PROVIDER` / `STT_API_KEY` / `STT_MODEL` | from ADR | `faster_whisper`, `vosk`, `fake`, `sarvam` (ADR 0036) |
| `TTS_PROVIDER` / `TTS_API_KEY` | from ADR | `piper`, `kokoro`, `fake`, `sarvam` (ADR 0036) |
| `VOICE_PIPELINE` | `cascaded` | cascaded, realtime (realtime needs a vendor key; ADR 0002) |
| `VOICE_LANGUAGES` | `en,hi` | Comma list; first is the default reply language. Supported locally: en, hi |
| `VOICE_PREEMPTIVE` | 1 | Start the LLM before end of turn is confirmed (LiveKit preemptive generation) |
| `VOICE_TURN_DETECTOR` | `model` | `model` = LiveKit multilingual end-of-turn model, `vad` = silence only |
| `VOICE_MODELS_DIR` | `~/.cache/demo-agent/models` | Local STT/TTS model files (`python -m demo_agent.voice.models`) |
| `MAX_TOOL_STEPS` | 8 | |
| `ACTION_NUDGE` | 1 | Nudge (max 3 per turn) when the model announces an action but calls no tool (ADR 0009) |
| `CONTRACTS_DIR` | (repo `packages/contracts`) | Where the worker reads tool schemas; set in the container image |
| `PLAYBOOK_MATCH_THRESHOLD` | 0.82 | |
| `SCREENSHOT_MAX_WIDTH` / `SCREENSHOT_JPEG_QUALITY` | 1280 / 70 | |
| `VIDEO_FPS_WIDGET` / `VIDEO_FPS_MEETING` | 20 / 15 | |
| `FILLER_DELAY_MS` | 900 | |
| `IDLE_PROMPT_S` / `IDLE_END_S` | 60 / 180 | |
| `ADDRESSED_CONFIDENCE_MIN` | 0.7 | meeting classifier threshold |
| `LIVE_TESTS` | 0 | 1 enables tests against paid providers |
| `LIVE_MEETINGS_API_URL` / `LIVE_MEETINGS_TOKEN` / `LIVE_MEETINGS_APP_ID` | empty | live meeting tests only: Gateway base URL, editor JWT, app id (docs/runbooks/meetings-live-tests.md) |
| `LIVE_MEETING_URL_ZOOM` / `_TEAMS` / `_MEET` | empty | live meeting tests only: one test meeting per platform; never logged |
| `LIVE_MEETINGS_SLOW` / `LIVE_MEETINGS_RELAY` | 0 | live meeting tests only: add the 10-min lobby timeout test / the two-speaker test (needs the relay, B-015) |
| `EVAL_BUYER_MODEL` | empty (= `LLM_FAST_MODEL`) | Eval runner, live mode only: model that writes `generate` buyer turns (ADR 0023) |
| `PRICES_FILE` | `/app/config/prices.yaml` | cost accounting: `llm` per model, optional `stt` (per minute) / `tts` (per million chars) per provider and `meeting` (per minute); see ADR 0022 |

## 3. Kubernetes (Phase 3, `infra/helm`)
- One chart per service plus umbrella chart. Namespaces: `demoagent-system` (control plane), `demoagent-workers`.
- Workers: Deployment with `replicas` driven by KEDA ScaledObject on Redis metric `ready_workers < WARM_POOL_SIZE`
  (scale-up) and RabbitMQ queue length; `terminationGracePeriodSeconds: 90`; resources requests 2 CPU / 4 Gi,
  limits 3 CPU / 6 Gi; `/dev/shm` emptyDir medium Memory 1 Gi; runAsNonRoot; readOnlyRootFilesystem except `/tmp`.
- NetworkPolicy for workers: egress only to DNS, LiveKit, Core.Api/Gateway, RabbitMQ, Redis, object store, model/voice
  provider domains (via egress gateway with FQDN allowlist), and tenant app domains (dynamic: worker uses an egress proxy
  that enforces the session's allowlist; the Orchestrator writes it to Redis at assignment and Core.Api on every app
  allowlist change, ADR 0044). Workers' Redis user has no access to `egress:*` (Redis ACL, `redisAcl` in the values).
- Control plane: HPA on CPU 70%; PodDisruptionBudgets; Postgres managed (Azure Flexible Server / RDS) with PITR.
- Regions: separate clusters per region (`in`, `eu`, `us`); tenant `region` pins data and workers.
- Secrets via CSI secrets store driver. No secrets in Helm values.
- Implemented in `infra/helm/demo-agent` (one umbrella chart; `values.yaml` prod-shaped, `values-dev.yaml`), with the egress proxy in `infra/egress-proxy`. Workers default to a KEDA ScaledJob (a fresh pod per session) instead of a Deployment; NetworkPolicies are default-deny; see ADR 0028. CI runs `helm lint --strict` and `helm template` only.

## 4. Observability
Metric names, types and labels: `infra/prometheus/metrics.yaml` (the catalogue; a worker unit test checks every
dashboard query and alert rule against it). Session-level metrics are derived by Core.Api from session events, worker
CPU/memory by the Orchestrator from heartbeats, per-call latencies by the worker (ADR 0022).
### Dashboards (`infra/grafana/dashboards`)
1. **Voice latency**: `voice_turn_latency_ms` p50/p90/p99 by channel; breakdown stacked by span (eos, stt, llm, tts).
2. **Agent reliability**: tool success rate by tool, `tool_errors_total` by code, guardrail blocks, playbook success by playbook, sessions by end_reason.
3. **Capacity**: ready workers per region, assign wait time, session start time p90, worker CPU/mem.
4. **Cost**: cost per session minute by tenant and component; LLM tokens by model.
5. **Meetings** (`05-meetings.json`, ADR 0040): bots by state, time-to-admit, waiting-room timeouts, addressed-check rate and confidence distribution; also join failures, meeting commands, meeting voice turn p50/p90 and meeting sessions by end reason.
### Alerts (Prometheus rules)
| Alert | Condition | Severity |
| --- | --- | --- |
| VoiceLatencyHigh | p50 widget turn > 1.5 s for 10 min | page |
| NoWarmWorkers | ready workers = 0 for 2 min in a region | page |
| ToolErrorSpike | tool error rate > 10% for 10 min | warn |
| LoginFailures | > 3 `LOGIN_FAILED` for one app in 15 min | warn (notify tenant admins too) |
| ProviderCircuitOpen | any provider circuit open > 5 min | warn |
| BriefDelay | p95 brief delay > 5 min | warn |
| MeetingJoinFailures | > 20% failed joins in 30 min | warn |
| MeetingBotsFailing | > 20% of bots that started joining ended `failed` in 30 min | warn |
| MeetingVoiceLatencyHigh | p50 meeting turn > 1.8 s for 10 min | warn |
| MeetingWaitingRoomTimeouts | > half of the bots in a lobby timed out in 1 h (and >= 3) | warn (no status page) |
Each rule also has a `runbook` annotation (`docs/runbooks/*.md`); customer-visible ones carry `status_component` /
`status_impact` for the status page. Meta-alerts on the alerting path (`Watchdog`, `AlertNotificationsFailing`,
`AlertRuleEvaluationFailing`) are in `infra/prometheus/meta-alerts.yml`.
### Alert routing (`infra/alertmanager/alertmanager.yml`, ADR 0029)
| Match | Receiver | Destination file in `/etc/alertmanager/secrets/` |
| --- | --- | --- |
| `alertname=Watchdog` | heartbeat | `heartbeat_url` (dead man's switch) |
| `status_component` set (continue) | statuspage | `statuspage_webhook_url` (Alertmanager webhook JSON v4) |
| `notify_tenant_admins="true"` (continue) | tenant-admins | none yet (task 3.3) |
| `severity="page"` | oncall-page | `pagerduty_routing_key`, `slack_webhook_url` (alternative: oncall-page-opsgenie, `opsgenie_api_key`) |
| `severity="warn"` / anything else | oncall-warn | `slack_webhook_url` |
No env vars: Alertmanager reads these files at send time; placeholders in `infra/alertmanager/secrets.example/`.
Runbook: `docs/runbooks/alert-routing.md`.
### Logging fields (every log line)
`ts, level, service, env, region, trace_id, span_id, tenant_id, session_id, turn_id, worker_id, event, msg`.
