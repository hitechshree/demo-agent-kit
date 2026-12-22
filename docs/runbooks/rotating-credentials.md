# Runbook: rotating credentials

Three kinds of secret, three procedures:
1. **Target-app credentials** (a tenant's demo test account), stored through `ISecretStore`.
2. **Internal secrets** (database roles, RabbitMQ, LiveKit, signing keys), in `.env` locally and in the vault in
   the cloud.
3. **Provider API keys** (LLM, STT/TTS, Recall.ai, CRM OAuth apps, Slack) and on-call receiver secrets.

Rules for every rotation: never paste a secret into a ticket, chat, commit, log or shell history (hard rules 4 and 12;
use `read -s` or your vault's UI); rotate in a quiet window when the table says sessions are affected; revoke the
old value only after the checks pass; write who/when/why in the change log (not the value).

> **Cloud status:** Core.Api and PostProcessing refuse the plaintext file store outside local/dev/test, and the
> vault adapters for `SECRET_STORE_KIND=azure_kv|aws_sm` are not built yet (task 3.6, HUMAN-TODO item 19). Helm
> charts with the CSI secrets store driver are task 3.6 too. The cloud steps below describe the intended
> procedure; until those land, staging/prod cannot run.

## 1. Target-app credentials (ISecretStore)
**Where:** secret ref `tenant/<tenant_id>/app/<app_id>/login` (set by `POST /v1/apps`, kept in
`core.target_apps.credential_ref`), JSON `{username, password[, totp_secret]}`. Written only by
`PUT /v1/apps/{id}/credentials` (admin; audit `app.credentials.set`); read only by the worker at session start
(`session/lifecycle.py` `_prepare` -> `secrets.get_login`), never logged (the `LoginCredential` repr is masked).

**Effect of a change:** the next session start uses the new value; no restart. Sessions already live keep their
signed-in browser. The worker's login cache (Redis key `storage:<app_id>:<credential_version>`, AES-GCM with
`WORKER_STATE_KEY`, TTL 6 h; `session/storage_state.py`) is keyed by an HMAC of ref + username + password, so a new
password never reuses cookies cached for the old one.

**Zero-downtime procedure (preferred):**
1. Ask the tenant to create a second test account in their sandbox with the same data and permissions.
2. They (or an admin in the console Apps page) send it with `PUT /v1/apps/{app_id}/credentials`.
3. Run `POST /v1/apps/{id}/test-login` and poll `GET /v1/jobs/{job_id}` (ADR 0041), or run one demo, and check there
   is no `LOGIN_FAILED` for the app (Grafana "Agent reliability", `session_errors_total{code="LOGIN_FAILED"}`).
4. The tenant disables the old account **and revokes its sessions** in their app (our cached storage states for the
   old password expire within 6 h, but only the tenant can invalidate cookies already issued).

**Same-account procedure (password change):** do steps 2-3 within minutes of the tenant changing the password; in
between, sessions fail with `LOGIN_FAILED` (or start from a still-valid cached cookie). Expect the `LoginFailures`
alert if more than 3 sessions fail in 15 min.

**Leaked credential:** treat as above, immediately, plus: check `core.audit_log` for `app.credentials.set` entries
you did not expect, and ask the tenant to review the test account's activity.

**Local file store warning:** `infra/scripts/gen_dev_secrets.py` rewrites `run/secrets/dev-vault.json` from scratch
on every run, which deletes every credential stored through the API in that file. Re-enter them with
`PUT /v1/apps/{id}/credentials` after running it.

## 2. Internal secrets
**Local / dev (compose):** values live in `.env` (gitignored). `gen_dev_secrets.py` never changes an existing value;
to rotate one, delete its line from `.env` (and the line of every derived value, e.g. `POSTGRES_CONNECTION` for
`POSTGRES_APP_PASSWORD`), run `python infra/scripts/gen_dev_secrets.py`, apply the server-side step below, then
`docker compose -f infra/docker-compose.yml --env-file .env up -d` to recreate the consumers. Every compose service
receives the whole `.env` (HUMAN-TODO item 21: one env file per service before production).

**Cloud (intended, not built yet: task 3.6):** write the new version in Key Vault / Secrets Manager, let the CSI
driver sync it, roll the consumers (`kubectl rollout restart deployment/<svc>`), then disable the old version.

| Secret (env var) | Consumers | Server-side step | Impact during rotation |
| --- | --- | --- | --- |
| `POSTGRES_APP_PASSWORD` / `_MIGRATOR_` / `_OPS_` (and the three `POSTGRES_*_CONNECTION`) | all .NET services; migrator: `make migrate`; ops: Core.Api partitions, Orchestrator, metering | as superuser: `ALTER ROLE demoagent_app PASSWORD '<new>';` (resp. `demoagent_migrator`, `demoagent_ops`). The init script only runs on an empty volume | connections opened with the old password keep working; new ones fail until the service restarts. Restart right after `ALTER ROLE` |
| `RABBITMQ_PASSWORD` (+ `RABBITMQ_URL`) | every service and worker | `rabbitmqctl change_password demoagent '<new>'` (or the management UI) | consumers reconnect only after restart; worker events queue in memory briefly. Quiet window |
| `OBJECT_STORE_SECRET` | MinIO root user, workers (artefact upload), Core.Api | MinIO reads it from its env: recreate `minio`, then consumers | uploads at session end fail during the gap (session still completes, `_guarded("upload")`) |
| `LIVEKIT_API_KEY` / `LIVEKIT_API_SECRET` | LiveKit server, Orchestrator (`TokenMinter` mints visitor and worker room tokens), workers | LiveKit reads `LIVEKIT_KEYS` from env: recreate `livekit` | live rooms drop; visitor tokens (35 min) stop working. Quiet window only |
| `WORKER_TOKEN_SIGNING_KEY` | Orchestrator (signs, HS256) and Core.Api (validates `/internal/v1/worker/*`, `WorkerAuth`) | none; one key, no overlap support | sessions assigned in the gap fail with `CONTEXT_FAILED`. Restart both at once, quiet window |
| `ORCHESTRATOR_API_TOKEN` | Core.Api (client) and Orchestrator (`AssignmentEndpoints`) | none | `POST /v1/sessions` answers 503 until both restarted |
| `WORKER_STATE_KEY` | workers only | none; also delete stale `storage:*` keys in Redis if you want them gone now | cached logins no longer decrypt; each app's next session logs in with the password. No outage |
| `IP_HASH_KEY` | Gateway and Core.Api (`IpHasher`) | none | per-address rate-limit windows and `client_ip_hash` grouping restart from zero |
| `FAKE_IDP_SIGNING_KEY`, `FAKE_IDP_USER_PASSWORD` | local fake IdP only | recreate `fake-idp` | local logins only |
| `WIDGET_PUBLISHABLE_KEY` | dev seed only; real tenants use `core.tenants.widget_key` | publishable, not secret: to change a tenant's key, update `widget_key` (ops role) and the tenant's embed snippet together | widget sessions fail with 401 "Unknown widget key" between the two |
| `STAGE_TOKEN_SIGNING_KEY`, `DATA_PROTECTION_KEY`, `WEBHOOK_SIGNING_SECRET` | generated into `.env` / the dev vault, but no service reads them on `main` yet (stage tokens: task 2.1/2.2; outbound webhook signing: task 3.3; meeting URL encryption: task 2.1) | none yet | none yet; the owning task must document its rotation (key ids / overlap) |

After any internal rotation: all containers healthy (`docker compose ps`), one demo end to end, no `CONTEXT_FAILED`,
`START_FAILED` or `MEDIA_FAILED` error events in `GET /v1/sessions/{id}/events`, and `NoWarmWorkers` not firing.

## 3. Provider API keys
| Key (env var) | Read by | Notes |
| --- | --- | --- |
| `OPENAI_API_KEY` | worker (`providers/llm.py build_provider`, models `openai/...`), PostProcessing briefs (`LlmEndpoint`, `LLM_STRONG_MODEL=openai/...`) | keyless local mode uses Ollama |
| `GOOGLE_API_KEY`, `ANTHROPIC_API_KEY`, `AZURE_OPENAI_API_KEY` / `AZURE_OPENAI_ENDPOINT` | read into worker settings; no adapter uses them on `main` yet | adapters are pending real keys (ADR 0005) |
| `STT_API_KEY`, `TTS_API_KEY` | worker voice pipeline (vendor adapters need keys; local engines `faster_whisper`/`piper` do not) | |
| `RECALL_API_KEY`, `RECALL_WEBHOOK_SECRET` | Meetings service (not built yet: task 2.1; spike only) | the webhook secret also verifies inbound hooks: rotate in Recall's dashboard and here together |
| `HUBSPOT_CLIENT_SECRET`, `SALESFORCE_CLIENT_SECRET` | Integrations (not built yet: task 3.3) | tenant OAuth tokens live in the secret store under `core.integrations.secret_ref` |
| `SLACK_SIGNING_SECRET`, `SLACK_BOT_TOKEN` | `/demo-agent` Slack command (not built yet: task 2.5) | tenant brief webhooks are tenant secrets (`webhook_url`), rotated by the tenant |
| Alertmanager receivers: `run/secrets/alertmanager/{pagerduty_routing_key, opsgenie_api_key, slack_webhook_url, statuspage_webhook_url, heartbeat_url}` | Alertmanager (ADR 0029) | files are read at send time: replace the file content, no restart. See [alert-routing.md](alert-routing.md) |

Procedure:
1. Create the new key at the vendor (most allow two active keys; Recall/Slack signing secrets do not, so rotate those
   in a quiet window).
2. Put it in `.env` / the vault. Restart the consumers: `postprocessing` and `worker`. Workers exit after every
   session (hard rule 6) and compose restarts them with the current env only when recreated:
   `docker compose -f infra/docker-compose.yml --env-file .env up -d worker postprocessing`. Recreating stops live
   worker containers (10 s SIGTERM grace, `sigterm_grace_s`), so do it in a quiet window or wait for
   `GET /v1/sessions/live` to be empty.
3. Check: a demo turn answers (no `LlmUnavailableError` apology), `llm_tokens_total{model=...}` increases for the
   expected model, briefs show `model` not `fallback`, no 401s from the vendor in the logs.
4. Revoke the old key at the vendor. Check the vendor's usage page shows no further calls with it.

A leaked provider key: revoke first and accept a short outage (switch models as in
[provider-outage.md](provider-outage.md) to shorten it), then rotate.
