# 0015: Worker production lifecycle (task 1.5)

Status: accepted
Date: 2026-12-15

## Context
Task 1.5 turns the Phase 0 worker stub into the production lifecycle of 04-worker.md section 1:
connect, warm up, register as ready, take exactly one `AssignSession`, start the session within the budget, run it,
end it, report it, exit. It also adds the encrypted login cache, sandbox reset, event batching to Core.Api,
`SessionCompleted` with usage and artefact refs, artefact upload, and the recovery pieces of section 14.

## Decisions
1. **State machine with enforced budgets** (`session/state.py`, `session/lifecycle.py`). Phases and allowed
   transitions are exactly those of section 1. Each budget is a timeout: connect 20 s, warm 15 s, session start
   (`assigned`) 4 s, `ending` 60 s, heartbeat every 5 s with TTL 15 s. A failure before `live` records an `error`
   event (`{code, stage: "assigned"}`; codes `INVALID_ASSIGNMENT`, `CONTEXT_FAILED`, `CREDENTIAL_MISSING`,
   `RESET_FAILED`, `LOGIN_FAILED`, `MEDIA_FAILED`, `ASSIGN_TIMEOUT`, `START_FAILED`), sends
   `SessionCompleted(worker_error)` so the session is closed at once instead of waiting for the sweeper, and exits 1.
   The contract has no `session.failed` event type; the `error` event plus `worker_error` stands for it. Once `live`,
   the session always goes through `ending`, even when the live loop crashes. SIGTERM in `ready` leaves the pool and
   exits 0; in `live` it ends the session with `worker_error` after 10 s.
2. **Session context from Core.Api.** `AssignSession` does not carry the app, map, forbidden rules or persona. The
   worker reads them from `GET /internal/v1/worker/session` on Core.Api with the worker JWT from `AssignSession`
   (03-api.md section 1). Core.Api validates it as a second bearer scheme (`Worker`, HS256, issuer Orchestrator,
   audience control plane, `scope=worker`), shared with the Orchestrator through `DemoAgent.Shared.Auth.WorkerTokens`.
   The route accepts only that scheme and admin routes never accept it. Session and tenant come only from the token
   (hard rule 7); an ended session answers 409. The response holds no credential or credential ref. The Gateway does not
   route `/internal`. The worker checks that the context matches the assignment (session, app, map version).
3. **Login hints.** `login_url_globs` and `home_marker` are kept in the app's `login_script` document until the map
   import format of task 1.9 gives them a home; the dev seed sets them for the fixture app. (Superseded by ADR 0021:
   they now live on the map version, with `login_script` as the fallback.)
4. **Encrypted storage-state cache** (`session/storage_state.py`, `browser/login.py:sign_in`). Key
   `storage:<app_id>:<credential_version>`, TTL 6 h. AES-256-GCM with keys derived by HKDF-SHA256 from
   `WORKER_STATE_KEY` (at least 32 characters), the Redis key as associated data (an entry copied under another key
   does not decrypt and is deleted). The credential version is an HMAC of the credential ref and the credential, so a
   rotated password starts a fresh cache and nothing about the password is stored. Cache errors mean a fresh password
   login, never a failed session.
5. **Chromium warm, context per session.** `ChromiumHost` launches Chromium in `warming`; the session's context is
   created in `assigned` with the app's viewport, the restored storage state and, when the tenant allows recording,
   Playwright's video recording. One context per session (hard rule 6).
6. **Recording format.** The recording is Playwright's context video (`recording.webm`, VP8) instead of the
   `recording.mp4` of the contract example: it needs no ffmpeg in the worker and is what the browser already produces.
   It shows the product screen only; voice is not mixed in yet (the voice pipeline is task 1.7). Artefact keys are
   `tenants/<tenant_id>/sessions/<session_id>/{transcript.json, actions.jsonl, recording.webm}` in bucket `sessions`
   (MinIO when `OBJECT_STORE_ENDPOINT` is set, a file store under `OBJECT_STORE_PATH` in local/dev/test only). A failed
   upload leaves that ref null; it never blocks `SessionCompleted`.
7. **Event batching** (`session/events.py`). Every 2 s, or as soon as 200 are pending, and at the end. Payloads are
   redacted before they leave the worker (emails `j***@acme.com`, phone digits but the last two, values under
   secret-like keys replaced; hard rule 12). A failed publish is retried 3 times and the events stay pending; at most
   5,000 pending (oldest dropped and counted). Batches go to exchange `demo.sessions` with routing key
   `session.events`. Core.Api consumes them (`SessionEventBatchHandler`): written under the batch's tenant with RLS,
   only for an open session of that tenant, only events of that session, timestamps within 10 minutes of the session,
   object payloads up to 16 KB; inserted with one `unnest` statement and `ON CONFLICT DO NOTHING`, so redelivery is
   harmless.
8. **Recovery (section 14)** as small injectable pieces in `session/recovery.py`: `LlmGuard` (first-token timeout
   `4 s`, one retry on the next model of `LLM_FALLBACK_MODELS`), `CircuitBreaker` (5 failures in 30 s per provider,
   30 s open), `reconnect` (0.2, 0.5, 1, 2 s), `TtsHealth` (captions only after 5 s down, buyer told once),
   `recover_browser`, `with_relogin`, `IdleTracker` (prompt at 60 s, end at `limits.idle_seconds`), `AbuseTracker`
   (one warning, then `abuse`; 3 off-topic attempts count as one strike). Tasks 1.6 (agent brain) and 1.7 (voice)
   call them from the turn loop.
9. **Live media.** `LiveKitRunner` joins the room with the agent token, publishes the `product` screen track and
   watches visitor join/leave and chat packets; replies are sent as captions until the voice pipeline exists.
   `watch_session` ends the session on buyer left, a requested end, `max_minutes` or idle.
10. **Worker ids** are random per process (`w-<16 hex>`) unless `WORKER_ID` is set; compose leaves it unset so a
    restarted container never reuses an id.
11. **Review hardening (three reviews, 2026-12-15).**
    - The worker declares its `worker.<id>` queue before it joins the ready pool. A ready heartbeat refreshes
      `worker:<id>` with `SET ... GET` and re-adds the worker to the pool only if the key was gone, so a worker the
      Orchestrator just popped is never offered twice. An assignment that arrives while SIGTERM is handled is
      closed with `worker_error` (`WORKER_STOPPING`), never dropped.
    - Every ending and failure step is guarded and time-boxed (5 s each); `SessionCompleted` is always attempted,
      each publish bounded by 5 s. Event batches are removed by event id after a publish, so an overflow during a
      retry never deletes newer events.
    - Recording starts only after sign-in (a fresh context with the signed-in state), so the video never shows the
      login form (hard rule 4). A cached login that fails to restore is forgotten and replaced by a password login.
    - The reset hook is re-checked by the worker before each call (Core.Api checked it when saved): https only,
      every resolved address must be public, and the request goes to the checked address with the host name kept in
      the Host header and TLS SNI. Local, dev and test allow http and private addresses (the fixture app).
    - Redaction also masks JWTs, `Bearer`/`Basic` values and secret query parameters; secret keys match whole key
      names (`access_token`, not `input_tokens`); phone masking leaves dates, amounts and ids under 10 digits.
    - Core.Api keeps a batch that arrives up to 15 minutes after the session ended (the last batch can follow
      `SessionCompleted`), caps a session at 20,000 events, measures payloads in UTF-8 bytes, skips null events,
      and creates a missing monthly partition and retries once. The batch's tenant/session pair is trusted from
      the broker: any holder of the shared broker login could add events to a live session whose ids it knows.
      This closes with per-worker broker users (HUMAN-TODO item 21); signing batches with the worker JWT is the
      fallback if per-worker users are not possible.
    - Without `WORKER_TOKEN_SIGNING_KEY` (dev/test only) the worker route answers 403 instead of erroring; a key
      shorter than 32 bytes stops Core.Api at start-up.

## Deferred
- The in-room LiveKit path and the RabbitMQ bus run only against a real server (no Docker or WebRTC on the build
  machine); they are covered by HUMAN-TODO items 21 and 22.
- Reset playbooks (`reset_method=playbook`) are skipped with a warning until the playbook engine (task 1.9).
- SSO login script replay arrives with recorded login scripts (task 1.9).
- Per-worker broker credentials and a minimal worker environment (HUMAN-TODO item 21).

## Consequences
- Core.Api now needs `WORKER_TOKEN_SIGNING_KEY` and `RABBITMQ_URL` outside local/dev/test.
- `session_events` grows with worker events; the monthly partitions and retention job already bound it.
- `SessionCompleted.recording_ref` points at a webm file.
