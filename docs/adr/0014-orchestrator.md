# 0014: Orchestrator and control-plane messaging (task 1.4)

Status: accepted
Date: 2026-12-15

## Context
Task 1.4 builds `DemoAgent.Orchestrator`: the warm-worker pool in Redis, assignment within `ASSIGN_TIMEOUT_MS`,
LiveKit and worker token minting, session status on heartbeat and completion, recycling, and the `ready_workers` and
`assign_wait_ms` metrics. It is the first control-plane service that sends RabbitMQ messages to the Python worker.

## Decisions
1. **RabbitMQ.Client 7.3.1 instead of MassTransit (stack change, approved by the owner on 2026-12-15).**
   MassTransit 9 needs a commercial license; MassTransit 8.5.13 is free but gets no upstream fixes after 2026, and
   would need raw-JSON mode and custom topology to talk to a non-.NET worker anyway. The control plane uses the official
   client behind `IMessagePublisher` / `IMessageHandler<T>` (`DemoAgent.Shared.Messaging`): plain snake_case JSON of
   the generated contracts, persistent messages, publisher confirms, mandatory publishes reported as unroutable,
   one consumer per queue (prefetch 20). Handlers are idempotent; a failing handler is retried in process (0.2 s, 1 s,
   3 s), then the message is rejected to the fanout exchange `demo.dead` and parked in the quorum queue
   `dead.letters`, as is invalid JSON. The client's automatic recovery is off: consumers and the publisher reconnect
   themselves, so there is one reconnect mechanism and no duplicate consumers. An outbox is left for later tasks.
   CLAUDE.md section 4 is updated.
2. **Pool layout (04-worker.md section 1).** A ready worker adds itself to `workers:ready:<region>` and refreshes
   `worker:<id>` (TTL 15 s) with each heartbeat. The Orchestrator takes a worker with `SPOP` (atomic across
   instances), skips members whose heartbeat key is gone, and polls every 100 ms until the timeout; then the answer is
   "no capacity" and Core.Api answers 503. Assignments are kept in the hash `orchestrator:assignments:<region>`.
3. **Delivery to the worker.** `AssignSession` goes on the default exchange to `worker.<id>`, mandatory with
   confirms. The worker declares that queue itself (exclusive, auto-delete; task 1.5), so a dead worker's queue is
   gone and the publish comes back unroutable: the Orchestrator tries the next worker. If the broker does not confirm
   (down, nack, no confirm within 2 s), the worker may or may not have the session, so the Orchestrator never puts it
   back (a worker never gets two sessions, hard rule 6) and answers "no capacity". `AssignSession` expires after 30 s
   in the queue. Worker ids are accepted only as `^[a-z0-9][a-z0-9-]{0,63}$`, since they come from Redis and end up in
   a queue name, a LiveKit identity and the worker JWT.
4. **Tokens.** HS256 JWTs minted with Microsoft.IdentityModel (no LiveKit SDK in .NET): the visitor may join room
   `s_<session_id>`, publish its microphone only and subscribe, 35 min; the agent (`agent_<worker>`) may publish
   voice and screen, for the persona's `max_minutes` plus 10 min. The worker JWT (issuer `demoagent-orchestrator`,
   audience `demoagent-control-plane`, claims `session_id`, `tenant_id`, `scope=worker`) is signed with
   `WORKER_TOKEN_SIGNING_KEY` and travels in the new optional `AssignSession.worker_token` field (additive contract
   change). Keys under 32 bytes are refused at startup.
5. **Internal API.** Core.Api calls `POST /internal/v1/assignments` with `Authorization: Bearer
   ORCHESTRATOR_API_TOKEN` (generated internal secret, compared in constant time). The Gateway has no route to it and
   compose does not publish the Orchestrator's port. The request carries what `AssignSession` needs (map version,
   persona, visitor, `max_minutes`, `credential_ref`, region); `tenant_id` comes from the session Core.Api has just
   recorded under the validated JWT or widget key, never from the buyer (hard rule 7). Core.Api uses the client when
   `ORCHESTRATOR_URL` is set; without it, only in local/dev/test, session creation answers 503. Core.Api waits up to
   6 s, longer than the Orchestrator's 3 s wait plus 2 s publish, so it does not abandon a session the Orchestrator
   has just dispatched. If it still does (client gone), the session is marked failed in Core.Api; the worker gets no
   visitor and ends on the idle limit, and its busy heartbeat cannot move a failed session to live.
6. **Session status.** The Orchestrator writes `core.sessions` with the ops role (BYPASSRLS, as 02-database.md allows
   for it) using plain parameterized SQL. Messages from workers are only trusted as far as the Orchestrator's own
   assignment record (Redis) backs them: a busy heartbeat moves `assigned` to `live` only when that worker was
   assigned that session; `SessionCompleted` (own queue `session.completed.orchestrator`) is recorded only when the
   session has an assignment with the same tenant, and the update also requires that worker id (`failed` for
   `worker_error`). Stored values are bounded (duration up to 24 h, cost 0 to 10,000 USD, usage counters non-negative)
   and object refs are kept only under `tenants/<tenant_id>/`, so a worker cannot point a session at another
   tenant's transcript. Every 5 s a sweeper drops ready members whose heartbeat expired and fails sessions whose
   worker lost its heartbeat (after a 20 s grace from assignment); one bad record does not stop the sweep. Updates
   only move sessions out of open statuses, so repeated or late messages change nothing. The first busy heartbeat
   may arrive before Core.Api has written `assigned`; the next one (5 s later) takes the session live.
7. **Recycling.** A worker exits after its session (hard rule 6); compose restarts it (`restart: always` in the
   worker service, task 1.5), Kubernetes later. The Orchestrator does not start containers.
8. **Metrics** on meter `DemoAgent.Orchestrator`: `ready_workers` (gauge per region, from the sweeper) and
   `assign_wait_ms` (histogram, outcome `assigned` or `timeout`), exported over OTLP when
   `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

9. **Contract for the worker (task 1.5).** On becoming ready the worker sets `worker:<id>` before `SADD`, and
   repeats both on every ready heartbeat (so a worker the Orchestrator dropped re-enters the pool); it draws a fresh
   id per process; it declares `worker.<id>` exclusive and auto-delete; it accepts one `AssignSession` and rejects any
   later one; it writes refs under `tenants/<tenant_id>/sessions/<session_id>/`; it treats data packets from the
   visitor (`chat` topic) as untrusted input.

## Deferred (HUMAN-TODO item 21)
- Every worker uses the shared RabbitMQ user and gets the whole `.env` in compose. Before production: one broker user
  per worker with publish rights only to the exchanges it needs and read rights only to its own queue, a minimal
  env file per service, and TLS for PostgreSQL, Redis and RabbitMQ. Until then a compromised worker could still forge
  messages for a session it knows the ids of (bounded by the checks above).

## Consequences
- The Redis tests ran here against fakeredis 2.41.0 (no Docker); the RabbitMQ tests need Docker and did not run on
  this machine (HUMAN-TODO). The consumer's retry logic is covered by unit tests through `MessageDispatcher<T>`.
- Until task 1.5 the worker does not register in Redis or declare its queue, so end-to-end assignment needs 1.5.
- `ISessionControl` (ending a live session from Core.Api) is still unavailable; it needs the worker side.
