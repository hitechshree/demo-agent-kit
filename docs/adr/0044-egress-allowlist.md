# 0044: Egress allowlist writer, proxied browser, browser environment and Redis ACLs (follow-up of 3.6)
- Status: accepted (autonomous build; awaiting human review). Completes the "writer/worker side" left open in ADR 0028
  decision 5, plus three items from the security review of main. Squid itself was not run (needs Docker/a cluster).

## Context
ADR 0028 built the egress proxy (Squid + `infra/egress-proxy/egress_allowlist.py`) but nothing wrote the per-session
state it reads, and the worker never used the proxy, so in a cluster a target app was unreachable. The security
review added: (1) Chromium must use the proxy with per-session credentials, fail closed outside local/dev/test, and
refuse private addresses as a second layer; (2) Chromium inherited the worker's full environment (LLM/STT/TTS,
Redis, RabbitMQ, LiveKit secrets); (3) workers must not be able to write another session's `egress:session:*` keys.

## Decisions
1. **Redis layout** (read by the helper, written only by the control plane; `DemoAgent.Shared.Egress.EgressKeys`):
   - `egress:session:<session_id>` HASH `token_sha256`, `app_id`, `url_allowlist` (JSON list, the app's allowlist when
     the session was assigned). TTL = session `max_minutes` + 10 min. Written atomically (MULTI: DEL, HSET, EXPIRE).
   - `egress:app:<app_id>` HASH `url_allowlist` (current list). TTL 24 h, rewritten on every app create/update.
   - The helper uses the app's current list when present, else the session snapshot. So an allowlist edit (narrowing
     included) reaches live sessions on the proxy's next check (external ACL `ttl=5`, see the 2026-12-23 amendment), and an expired app key never
     widens anything: the snapshot was read from the database at assignment.
2. **Orchestrator owns session grants.** Core.Api's `AssignRequest` now carries the app's `url_allowlist` (optional,
   additive; validated: at most 50 entries of at most 500 chars). Before taking a worker, `AssignmentService` creates
   a random token (32 bytes, base64url), writes the grant (only the SHA-256 of the token is stored) and sends the
   token in `AssignSession.egress_proxy_token` (new optional contract field). If the grant cannot be written the
   request answers no capacity (fail closed, no worker consumed); when no worker gets the session the grant is
   revoked (a failed revoke is left to the TTL). `RedisWorkerPool.RemoveAssignmentAsync` (session completed, or
   heartbeat lost in the sweeper) deletes the grant in the same transaction as the assignment. A request without an
   allowlist gets no grant and no token.
3. **Core.Api owns app keys.** `AppEgressSync` publishes after `POST /v1/apps` and `PUT /v1/apps/{id}`; Core.Api now
   needs `REDIS_URL` outside local/dev/test (local/dev/test without it: `NoEgressAllowlistStore`). The database
   change is already committed, so a Redis failure is not returned to the admin. Amended 2026-12-23 (review H2): the
   publish is tried 3 times (waits 200 ms, 1 s) on Redis/timeout errors, then logged (error); `AppEgressReconciler`
   (Core.Api hosted service, registered only with `REDIS_URL`) republishes every app's allowlist from
   `core.target_apps` through the ops role every 30 s (keyset pages of 500), so a failed publish, a Redis failover or a
   flushed key is repaired within one pass instead of leaving live sessions on an older, wider snapshot. Squid's helper
   caches are lowered to a few seconds (values `egressProxy.authCredentialsTtlSeconds`, `aclTtlSeconds`,
   `aclNegativeTtlSeconds`, default 5 s each, positive and negative): worst case for a narrowing to reach new requests
   is about 30 s + 5 s. Not covered: CONNECT tunnels and WebSockets already open keep running until they close (review
   H2b; needs `client_lifetime`/session teardown). App deletion does not exist yet; the 24 h TTL cleans up.
4. **Helper hardening.** Destination hosts and globs are compared in lower-case punycode (unicode globs are IDNA
   encoded; a wildcard inside an IDN label is refused); IP literals (v4, v6 with or without brackets) only match
   exactly, never through a wildcard; hosts containing fnmatch specials (`[`, `?`) are refused; `host:*` refused.
5. **Worker browser through the proxy.** `EGRESS_PROXY_URL` set: the warm Chromium (`ChromiumHost`) is launched with
   a browser-level proxy (Chromium needs one for per-context proxies), and the session's context is created with
   `proxy={server, username=<session_id>, password=<egress_proxy_token>}` (also after a context restart). The session
   fails with `EGRESS_PROXY_REQUIRED` when the variable is unset outside local/dev/test, and with
   `EGRESS_PROXY_TOKEN_MISSING` when the assignment carries no token. Default off for local dev. The change to
   `session/lifecycle.py` is limited to two `WorkerDeps` fields and the `proxy=` argument (another agent edits it).
6. **Private-address guard (second layer).** `PrivateAddressGuard` in the request route refuses (403, or 204 for a
   main-frame navigation; `guardrail.blocked` rule `private_address`) any http(s)/ws(s) URL whose host is, or
   resolves to, an address in `BLOCKED_CIDRS` (`browser/egress.py`): 0/8, 10/8, 100.64/10, 127/8, 169.254/16,
   172.16/12, 192.0.0/24, 192.168/16, 198.18/15, 224/4 (multicast), 240/4, ::, ::1, 64:ff9b::/96 and 64:ff9b:1::/48
   (NAT64), 2002::/16 (6to4), fc00::/7, fe80::/10 or ff00::/8 (IPv4-mapped IPv6 unwrapped and its IPv4 checked).
   The Helm `egressProxy.blockedCidrs` (Squid `blocked_dst`) is the same list (dev drops only 10/8); the worker unit
   test `test_blocked_cidrs.py` fails if they drift. Resolution failure or no address = refused. Results are cached
   60 s per host.
   `BROWSER_BLOCK_PRIVATE_NETWORKS` (default: on outside local/dev/test). The dev Helm values turn it off because the
   fixture app is in-cluster; the proxy's session allowlist still applies there. The proxy keeps its own
   `blocked_dst` (it resolves again, so DNS rebinding between the two checks is still stopped by Squid).
7. **Minimal Chromium environment.** Every launch (warm host, own browser, Xvfb) passes
   `env=browser_env(...)`: only PATH, HOME, TMP/TEMP/TMPDIR, locale, TZ, XDG_*, fontconfig and the Windows basics
   for local runs (plus `DISPLAY` for Xvfb). Playwright's default would pass the whole worker environment.
8. **Redis ACL users** (values `redisAcl`, rendered as the ConfigMap `redis-acl` with rules only, no passwords):
   `worker` gets `worker:*`, `workers:ready:*`, `storage:*` only, so it can neither read nor write any `egress:` key;
   `orchestrator` gets `egress:session:*` (plus pool keys), `core-api` gets `egress:app:*`, `egress-proxy` is
   read-only (`HMGET`, `HGET`) on `egress:*`. The vault object names for the worker, Core.Api and proxy `REDIS_URL`s
   are now per user. Redis ACLs cannot scope keys to one worker id; the per-session boundary is the grant itself.

## Not done / open
- Squid end to end (Needs a human, Docker or a cluster): see the steps in the task report.
- The worker's own httpx provider calls get `HTTP(S)_PROXY` = the workers port, which requires proxy auth; they do
  not send credentials yet, so provider calls from a worker pod would get 407. Either send the session credentials
  from the provider adapters or route provider calls through the `services` port. Not changed here (voice/providers
  are another agent's area).
- Test jobs (`RunTestJob`, ADR 0041, merged from main after this ADR) get no egress grant: their httpx checks share
  the 407 problem above in a cluster, and `RemoveAssignmentAsync` for a job id deletes a grant key that never existed
  (harmless).
- Explore mode (`MODE=explore`) launches Chromium without the proxy (it has no `AssignSession`); an explore job needs
  its own grant when explore workers run in a cluster.
- Gateway and Meetings ACL users are listed but their key use was not audited beyond the prefixes in code.
