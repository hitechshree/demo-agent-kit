# 0028: Security hardening: Helm chart, egress proxy, widget CAPTCHA, retention job (task 3.6)
- Status: accepted (autonomous build; awaiting human review). Nothing here was installed on a cluster: the chart is
  verified with `helm lint --strict` and `helm template` only.

## Context
TASK 3.6 asks for admin SSO, RBAC audit, config audit log, retention jobs, a PII redaction toggle, a widget CAPTCHA,
Helm charts with network policies and an egress proxy enforcing per-session allowlists, a red-team eval set, a
customer-facing security overview and a STRIDE threat model. This ADR records what was built and the decisions taken
where 07-infra-config.md section 3 and 02-database.md section 4 left room.

## Decisions
1. **One umbrella chart** `infra/helm/demo-agent` instead of "one chart per service plus umbrella": every service has
   the same shape (Deployment, Service, HPA, PDB, NetworkPolicy), so a `range` over `controlPlane.services` keeps one
   source of truth and avoids seven near-identical charts. Splitting later is mechanical.
2. **Two namespaces** (`demoagent-system`, `demoagent-workers`), created with Pod Security Admission `enforce:
   restricted`. Every pod: `runAsNonRoot` with a numeric `runAsUser` (image users are named, which kubelet cannot
   verify), `readOnlyRootFilesystem`, `allowPrivilegeEscalation: false`, `capabilities.drop: [ALL]`, seccomp
   `RuntimeDefault`, no service-account token. Writable paths are `emptyDir`s (`/tmp`; workers also `/dev/shm`,
   Memory, 1 Gi).
3. **Workers as a KEDA ScaledJob by default** (07-infra-config.md says Deployment + ScaledObject). A Deployment
   restarts an exited container *inside the same pod*, so `/tmp` and `/dev/shm` survive into the next session (weakens
   hard rule 6) and repeated exits run into CrashLoopBackOff. A ScaledJob gives each session a brand-new pod
   (`restartPolicy: Never`, `backoffLimit: 0`, `activeDeadlineSeconds` 2 h). Trigger: Prometheus query
   `clamp_min(WARM_POOL_SIZE - sum(ready_workers{region}), 0)`, strategy `accurate` with `pendingPodConditions:
   [Ready]` so starting pods count. `worker.kind: Deployment` remains for clusters without KEDA (values-dev).
   **Needs the lead's approval** (deviation from the doc).
4. **NetworkPolicies:** default deny ingress and egress in both namespaces; DNS and OTLP (4317 to the observability
   namespace) allowed for all pods; then per component exactly the peers in `ingressFrom` / `egressTo` and the
   external dependencies (managed Postgres, Redis, RabbitMQ, object store, SMTP, LiveKit) by CIDR. Only the Gateway and
   admin console accept traffic from the ingress controller. Workers accept no ingress; their egress is the egress
   proxy, Core.Api, RabbitMQ, Redis, object store and LiveKit (UDP range for media).
5. **Egress proxy = Squid + a stdlib Python helper** (`infra/egress-proxy`), the only pod with internet egress (public
   IPv4 on the allowed ports, private/link-local ranges excluded both in the NetworkPolicy and in `squid.conf`). Two
   ports: `services` (3129, control-plane services via `HTTP(S)_PROXY`; provider domains only) and `workers` (3128;
   basic proxy auth required). On the workers port the helper checks, per request, that the user is a session id
   whose Redis hash `egress:session:<session_id>` holds the SHA-256 of the presented password, and that the destination
   host:port matches the host part of that session's `url_allowlist` (globs; bare wildcards refused). Provider domains
   are allowed to any authenticated worker. Proxy logs carry host and session id only (no paths, no query strings).
   **How the worker passes its allowlist (sketch, NOT built):** at assignment the Orchestrator (or Core.Api) writes
   `HSET egress:session:<id> token_sha256 <sha256(proxy_token)> url_allowlist <json>` with a TTL of the session's max
   minutes + 10, and puts the random `proxy_token` into `AssignSession`; the worker launches Chromium with
   `proxy={"server": EGRESS_PROXY_URL, "username": session_id, "password": proxy_token}` and its httpx clients use
   the same credentials. Neither the writer nor the worker side exists yet, so the proxy currently refuses every worker
   request except provider domains for authenticated users, i.e. a target app would be unreachable in a cluster until
   this is built. Open item for the lead.
6. **Secrets by name only:** pods use `envFrom.secretRef` of a per-service Secret; when `secretStore.csi.enabled`, a
   `SecretProviderClass` per Secret syncs vault object *names* listed in values (Azure Key Vault or AWS Secrets
   Manager). No secret value exists in values or rendered output.
7. **Widget CAPTCHA** in Core.Api `POST /v1/sessions` (widget channel): count the tenant's widget sessions with the same
   `client_ip_hash` in the last hour (RLS scopes the count to the tenant, so the rule is per tenant and address, not
   global). At `CAPTCHA_SESSIONS_PER_HOUR` (default 3) the request needs `X-Captcha-Token`, verified through
   `ICaptchaVerifier`; otherwise **429** with type `captcha_required` (429, not 403, because the Gateway only lets the
   widget page read 2xx and 429 responses). `FakeCaptchaVerifier` (token `fake-captcha-pass`) in local/dev/test;
   `UnavailableCaptchaVerifier` (rejects all) elsewhere until a real provider adapter is added: fail closed. Without
   `IP_HASH_KEY` nothing can be counted and the rule is skipped. The Gateway's CORS preflight allows `x-captcha-token`.
   Widget UI for the challenge is not built.
8. **Retention job in Core.Api** (02-database.md section 4 places retention in PostProcessing): Core.Api already owns
   the ops connection and the object store registration, and task 3.5 is changing PostProcessing in parallel.
   `RetentionJob` (daily, `RETENTION_JOB_ENABLED`, default false; the chart sets true) deletes, per tenant, sessions
   requested before `now - data_retention_days`: first their artefacts (`recording_ref`, `transcript_ref`,
   `action_log_ref`, only keys inside `tenants/<tenant>/sessions/<session>/`), then brief, events and row in one SQL
   statement with an `audit_log` entry `retention.purged`. A failed artefact delete keeps the row for the next run.
   Batches of 200, at most 50 batches per tenant per run.

## Not done (listed for the lead)
- Admin SSO per tenant (SAML/OIDC), RBAC enforcement audit, audit log for all config changes, PII redaction toggle:
  not small; not started.
- Retention: dropping whole `session_events` partitions older than the maximum retention, deleting session artefacts
  that have no ref (screenshots; needs a prefix delete on `IObjectStore`), `meeting_url_enc` 24 h after `left_at`, and
  visitors left without sessions. Meeting tables are not on main yet; when they land, `meetings.meeting_bots` and
  `participants` rows must be added to the delete statement (FK to sessions).
- Egress proxy writer/worker side (decision 5), Core.Api `migrate` as a Helm hook Job, and an mTLS/service mesh.
- Red-team scenarios (`evals/scenarios/red_team.yaml`, 20) are validated against the runner's scenario schema but
  **unrun**: the runner (task 1.14) is not on main. The runner's 100% gate must also include the `red_team` set.

## Consequences
- A cluster install needs: KEDA (or `worker.kind: Deployment`), the secrets store CSI driver and provider, an ingress
  controller in `ingress.controllerNamespace`, a CNI that enforces NetworkPolicies, the vault objects named in
  `secretStore.csi.objects`, images pushed to `global.imageRegistry` (including `egress-proxy` from
  `infra/egress-proxy/Dockerfile`), and real CIDRs for `externalServices`.
- Chromium runs under PodSecurity restricted without `SYS_ADMIN`; its sandbox relies on unprivileged user namespaces
  being available on the node. If they are not, Chromium must run with `--no-sandbox`, and the pod boundary is then
  the only isolation: verify on the target node image.
