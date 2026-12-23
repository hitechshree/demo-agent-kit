# 0013: API Gateway (task 1.3)

Status: accepted
Date: 2026-12-15

## Context
Task 1.3 puts `DemoAgent.Gateway` (YARP) in front of the control-plane services: JWT validation, widget key and
Origin checks, the rate limits of 03-api.md section 2 in Redis, and the `/stage` and `/d/<slug>/<token>` pages.

## Decisions
1. **Routes.** `POST /v1/sessions` (anonymous, widget/link) and `/v1/**` (signed in) go to Core.Api;
   `/v1/hooks/meeting-provider` to Meetings, other `/v1/hooks/**` to Integrations (anonymous: providers sign their
   requests, the service verifies). `/v1/meetings/**` to Meetings. `/stage/**` and `/widget/**` are static assets.
2. **The Gateway has no database access.** Checking the widget key against the tenant's allowed origins needs the
   tenants table, which has FORCE RLS; giving an internet-facing process a role that bypasses RLS was rejected.
   The Gateway checks the key's format and that `Origin` is a serialized web origin, answers the CORS preflight and
   reflects the Origin only on `/v1/sessions`, never with credentials, and only on 2xx and 429 responses (the widget
   needs the session and Retry-After; errors stay unreadable). Core.Api stays the authoritative check (unknown key
   401, origin not allowed 403).
3. **Signed-in policy.** Authenticated and a non-empty GUID `tenant_id` claim; roles stay in Core.Api.
   JWT setup (asymmetric algorithms only, https metadata outside dev) is shared in `DemoAgent.Shared.Auth`.
4. **Rate limits.** Two stages: before authentication every request (except health probes) counts against a
   per-address limit (`CLIENT_RATE_LIMIT_PER_MINUTE`), so floods of bad tokens or page loads are limited too;
   after it the route limits below. Sliding windows in Redis (one Lua script: ZREMRANGEBYSCORE, ZCARD, ZADD, PEXPIRE, Redis `TIME`
   so instance clocks do not matter). Keys: sessions per HMAC of the client address per hour, admin per tenant+user
   per minute, webhooks per provider per second (only providers in `WEBHOOK_PROVIDERS` get their own bucket; other
   names share `other`, so a caller can neither mint keys nor starve a real provider by name). Every check that guards
   the sessions route matches it as routing does (trailing slash, any case). On a limiter error the Gateway logs an
   error and uses per-instance in-memory windows for 5 s (a breaker): limits stay in force, per instance, and an
   outage does not add a Redis timeout to every request. `/health/ready` fails without Redis. `REDIS_URL` and
   `IP_HASH_KEY` are required outside local/dev/test; dev without Redis uses the in-memory window, which keeps each
   key's own window length when it sweeps idle keys. Anonymous entry points get small body limits (sessions 64 KB,
   webhooks 1 MB). Webhook buckets count unsigned traffic too; verifying signatures before counting is left to the
   receiving services (Meetings, Integrations). *Amended by ADR 0046:* a per-address webhook bucket comes first, and
   the provider bucket is charged only for calls carrying the provider's signature headers.
5. **Client address.** ASP.NET trusts every proxy when its known-proxy lists are empty, so the Gateway reads
   `X-Forwarded-For` only when `GATEWAY_TRUSTED_PROXIES` lists networks, and otherwise uses the socket address.
   Outside local/dev/test the setting is required (`none` when clients connect directly), so a forgotten value
   cannot put every visitor behind a load balancer into one bucket. The address is hashed by group: IPv4 as is,
   IPv4-mapped IPv6 as IPv4, IPv6 by its /64 prefix (one host or subscriber usually holds a whole /64).
   Towards services it always replaces `X-Forwarded-*` and drops `Forwarded`. Core.Api trusts `X-Forwarded-For` from
   `INTERNAL_TRUSTED_NETWORKS`, so its limits and address hash see the visitor. It defaults to the private ranges in
   local/dev/test only and is required elsewhere (the Gateway's CIDRs). Core.Api, Meetings and Integrations must not be
   reachable except through the Gateway (Phase 3 NetworkPolicy); Meetings and Integrations have no auth of their own
   yet.
6. **Concurrent sessions** (03-api.md section 2) are enforced in Core.Api, which owns sessions: inside the request
   transaction under `pg_advisory_xact_lock` per tenant, open sessions (requested/assigned/live/ending, started in
   the last 2 hours) are counted against the plan limit and against 3 per visitor (a visitor without an email is
   counted by client address hash); refusal is 429 `rate_limited` with Retry-After. The lock wait is bounded with
   `lock_timeout = 3s`; a timeout is 503 `no_capacity`. **Assumption:** plan limits are not specified; built-in starter 2, growth 5, enterprise 20,
   internal 5, overridable with `PLAN_CONCURRENT_SESSIONS` until billing defines them.
7. **Link page** `/d/<slug>/<token>` is rendered by the Gateway: a small HTML page loading `/widget/v1/widget.js`
   full screen with the token as a data attribute. Slug and token are validated by pattern (else 404), values are
   HTML-encoded, and the page sends CSP (`frame-ancestors 'none'`), `Referrer-Policy: no-referrer` (the token must
   not leak to third parties), `no-store` and `X-Robots-Tag: noindex`. The token itself is checked by Core.Api when
   the widget creates the session.
8. **Shared code.** `ErrorCodes` and the RFC 9457 body shape moved to `DemoAgent.Shared.Http` so the Gateway's own
   401/403/429 bodies match Core.Api's. `DeploymentEnvironment` and `IpHasher` moved to Shared too.

## Consequences
- The Redis limiter is tested against a real Redis only where Docker or `TEST_REDIS_CONNECTION` exists (test trait
  `Category=Redis`); on the development laptop it is excluded (HUMAN-TODO).
- A wrong `INTERNAL_TRUSTED_NETWORKS` lets a caller inside those networks choose its address for rate limiting.
