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
     included) reaches live sessions on the proxy's next check (external ACL `ttl=30`), and an expired app key never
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
   change is already committed, so a Redis failure is logged (error) and not returned to the admin; live sessions
   then keep their snapshot until they end. App deletion does not exist yet; the 24 h TTL cleans up.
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
   resolves to, 0/8, 10/8, 100.64/10, 127/8, 169.254/16, 172.16/12, 192.168/16, ::, ::1, fc00::/7 or fe80::/10
   (IPv4-mapped IPv6 unwrapped). Resolution failure or no address = refused. Results are cached 60 s per host.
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

## Follow-up: security review 2026-12-23 (H1, M1)

- H1, browser bypass: with a proxy, Chromium launches with `--proxy-bypass-list=<-loopback>` and every proxy
  setting (launch and session context) carries `bypass: "<-loopback>"`, so localhost/127.0.0.1/[::1] also go
  through the proxy (Chromium's implicit loopback bypass is removed). All launches add
  `--force-webrtc-ip-handling-policy=disable_non_proxied_udp`, `--webrtc-ip-handling-policy=disable_non_proxied_udp`
  and `--disable-quic`, so WebRTC cannot use non-proxied UDP and HTTP/3 falls back to TCP through the proxy
  (the browser itself uses no WebRTC; media goes through the worker's LiveKit SDK). The worker NetworkPolicy was
  checked and left as is: default deny, egress only to the proxy, Core.Api, DNS/telemetry and the fixed private
  CIDRs of the worker's own services (RabbitMQ, Redis, object store, LiveKit); no internet egress. A
  NetworkPolicy cannot tell Chromium from the worker process in the same pod, so those private service CIDRs stay
  reachable at the network layer; the proxy flags above plus Squid's `blocked_dst` are what keep Chromium off them.
- M1, allowlist breadth: a host wildcard is allowed only as the whole leftmost label above a registrable domain
  (`*.acme.com`, `*.acme.co.uk`). `*`, `*.com`, `*.co.uk`, `a*`, `*-x.acme.com`, `a.*.acme.com` are rejected by the
  Orchestrator at assignment (`AllowlistHostRule`, before a worker is taken) and ignored by the proxy helper
  (`wildcard_host_ok`), same rule on both sides. No public suffix list is shipped (stdlib only in the helper):
  "registrable" means at least two fixed labels, three when the last two are `<co|com|net|org|gov|ac|...>.<cc>`
  (conservative: `*.co.de` is also refused). IP literals never take a wildcard; IDN hosts are checked in punycode.
  Core.Api does not yet validate the same rule when an admin saves an allowlist (open).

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
