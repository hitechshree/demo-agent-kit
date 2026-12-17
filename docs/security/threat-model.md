# Threat model (STRIDE per component)

Prepared for the external penetration test (TASK 3.6 item 5). Scope: everything in this repository as of task 3.6,
deployed with `infra/helm/demo-agent` (ADR 0028). Each component lists threats per STRIDE category, the mitigation
that exists today (with the file or ADR that implements it), the residual risk, and open items. "Not on main" means
the service is a skeleton on `main` and its mitigations come from the design docs, not verified code.

Legend: **S**poofing, **T**ampering, **R**epudiation, **I**nformation disclosure, **D**enial of service,
**E**levation of privilege. Residual: L(ow) / M(edium) / H(igh).

## 0. System overview and trust boundaries
```
Buyer browser (widget / share link / stage)    Tenant admin browser (admin console)     Meeting platform
        |  TLS                                          |  TLS + OIDC token                    | provider webhooks
        v                                               v                                      v
  [Ingress] --> Gateway (JWT, rate limits, CORS) --> Core.Api / Meetings / Integrations      (Gateway)
                                         Core.Api <--> Orchestrator --(AssignSession)--> Worker pod (1 session)
                                         Postgres (RLS)  Redis  RabbitMQ  Object store       |-- Chromium -> egress proxy -> target app
                                                                                             |-- LLM / STT / TTS via egress proxy
                                                                                             '-- LiveKit (media) -> buyer / stage
```
Trust boundaries: (B1) internet -> ingress; (B2) control plane -> worker (a worker runs a browser on an untrusted
target app page and an LLM fed with untrusted text); (B3) worker -> tenant target app (internet); (B4) control plane ->
external providers (LLM, meeting, CRM, email); (B5) application -> data stores; (B6) tenant -> tenant (logical, RLS).

Key assets: tenant target-app credentials, integration OAuth tokens, visitor PII and conversation data, recordings,
tenant configuration (maps, forbidden rules, personas), signing keys (worker JWT, IP hash key), availability of demos.

## 1. Gateway (`apps/control-plane/src/DemoAgent.Gateway`, ADR 0013)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Forged admin token; widget key used from a foreign site | JWT validation against the IdP (issuer, audience, lifetime) (ADR 0013); widget key format check + `Origin` required, origin-to-key match in Core.Api (`Widget/WidgetSessionMiddleware.cs`, `SessionCreateEndpoint.FromWidgetAsync`) | M: `Origin` is a browser control; scripts can send any Origin (bounded by rate limits and CAPTCHA) |
| T | Request smuggling / header spoofing (`X-Forwarded-For`) | `X-Forwarded-For` honoured only from `GATEWAY_TRUSTED_PROXIES` (required outside dev) (ADR 0013) | L |
| R | Abusive caller not attributable | Client address hashed (keyed HMAC, `Shared/Security/IpHasher.cs`) on sessions; structured access logs | M: no per-request audit at the gateway |
| I | Error details or CORS leaking responses to other origins | RFC 9457 problems without stack traces; CORS response headers only for 2xx/429 on the widget route | L |
| D | Floods on `/v1/sessions`, admin API, webhooks | Per-address, per-tenant/user and per-provider sliding windows in Redis (`RateLimiting/`), `CLIENT_RATE_LIMIT_PER_MINUTE`; HPA; CAPTCHA after 3 sessions/hour (ADR 0028) | M: volumetric DDoS needs an edge WAF (not in scope of the chart) |
| E | Reaching internal routes (`/internal/v1/worker`, orchestrator API) | Not routed by the Gateway; NetworkPolicies allow Core.Api ingress only from Gateway and workers (`infra/helm/demo-agent/templates/networkpolicies.yaml`) | L |
Open items: edge WAF/DDoS service; per-tenant admin IP allowlists.

## 2. Core.Api (`DemoAgent.Core.Api`, ADR 0011, 0012)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Worker impersonation on `/internal/v1/worker/*` | Separate bearer scheme: HS256 worker JWT bound to one session (`Auth/WorkerAuth.cs`, ADR 0015) | M: shared symmetric key; a leaked key mints tokens for any session |
| T | Cross-tenant writes by passing another `tenant_id` | Tenant only from JWT claim / key / link resolution, never body or query (hard rule 7); RLS on every tenant table (`Data/Migrations/Sql/0001_initial_up.sql`, ADR 0011) | L |
| R | Admin denies changing forbidden rules or deleting a visitor | `audit_log` append-only for app and ops roles (REVOKE UPDATE/DELETE); privacy actions audited (`Endpoints/PrivacyEndpoints.cs`); retention purges audited (`Retention/PostgresRetentionStore.cs`) | M: not every config change is audited yet |
| I | IDOR across tenants; PII in logs; registered URLs pointing at internal hosts (SSRF) | RLS + 404 for other tenants' ids; log masking (hard rule 12); `Api/UrlPolicy.cs` refuses private/loopback/link-local hosts outside dev | M: `UrlPolicy` is registration-time only (DNS rebinding) - the egress proxy is the runtime control |
| D | Expensive list/export queries; session creation storms | Cursor paging, export cap (`MaxExportEvents`), concurrency limits per plan and visitor with advisory lock (`Sessions/ConcurrencyLimits.cs`), monthly hard stop | L |
| E | Editor/viewer performing owner actions | Role policies on endpoints (`Auth/Roles.cs`) | M: RBAC enforcement audit (task 3.6 item 1) not done |
Open items: admin SSO per tenant; RBAC audit; audit entries for all config changes; asymmetric worker tokens.

## 3. Orchestrator (`DemoAgent.Orchestrator`, ADR 0014)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Fake worker registers in the ready pool and receives sessions (incl. credential refs) | Workers run only in the workers namespace with no ingress; Redis reachable only from allowed pods (NetworkPolicy); Redis auth via secret | M: no per-worker identity attestation |
| T | Tampering with `AssignSession` in transit | Broker access restricted by NetworkPolicy and credentials; TLS port 5671 in prod values | M: messages are not signed |
| R | Unclear which worker served a session | `worker_id` recorded on the session; heartbeats | L |
| I | Assignment API leaks session data | Internal API behind `ORCHESTRATOR_API_TOKEN`, reachable only from Core.Api (NetworkPolicy) | L |
| D | Pool exhaustion by session floods | Warm pool + KEDA scaling with `maxWorkers`; `no_capacity` 503 with Retry-After; plan concurrency limits | M |
| E | Orchestrator compromise -> mint worker JWTs for any session | Key only in its Secret | M |
Open items: signed assignment messages; mTLS between services.

## 4. Worker + browser (`apps/worker`, ADR 0009, 0015)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Target app page impersonates the agent's instructions (prompt injection) | Screen/doc text wrapped in `<untrusted_screen>`/`<untrusted_doc>` with a system rule to ignore it (`agent/prompts.py`, `agent/templates/demo_system.j2`, hard rule 5); red-team evals (`evals/scenarios/red_team.yaml`) | M: LLM behaviour is probabilistic; guardrails below are the hard stop |
| T | Model performs destructive actions (delete, billing, invite) | Typed tools only (hard rule 1); guardrail check before every action, forbidden rules + built-ins, `FORBIDDEN` + `guardrail.blocked` (`browser/guardrails.py`, `browser/executor.py`, hard rule 2) | L |
| R | Disputed agent actions in a demo | Every tool call and block is a session event; action log artefact (`session/events.py`, `session/artefacts.py`) | L |
| I | Credentials leak to the LLM, logs, events, buyer; screen shows other tenants' data | Credentials read from `ISecretStore` at start, never in prompts/events (`browser/login.py`, `providers/secrets.py`, hard rule 4); redaction of logs/events (`telemetry/redact.py`); one browser context per session, container exits after (hard rule 6), ScaledJob gives a fresh pod per session (ADR 0028) | M: the demo account itself may expose data the tenant did not intend to show |
| D | Hostile page hangs the browser or eats memory | Timeouts/waits (`browser/waits.py`), resource limits 3 CPU / 6 Gi, `/dev/shm` capped, `activeDeadlineSeconds`, idle and max-minute limits | L |
| E | Browser escape / pivot into the cluster; navigation to cloud metadata or internal services | URL allowlist + popup/download/file-input controls (hard rule 3); pod: non-root, no capabilities, read-only root, no SA token; NetworkPolicy: no ingress, egress only to proxy/Core.Api/brokers/media; proxy refuses private and link-local ranges (`infra/egress-proxy`) | M: Chromium sandbox depends on node user-namespace support (ADR 0028); per-session proxy allowlist writer and worker proxy wiring not built |
Open items: build the egress-proxy writer and worker proxy configuration (ADR 0028 decision 5); verify Chromium sandbox on the node image; run the red-team set at 100% once the runner is merged.

## 5. Meetings (`DemoAgent.Meetings` - not on main; ADR 0004, `apps/worker/demo_agent/meeting`)
| | Threat | Mitigation (design / worker code) | Residual |
| --- | --- | --- | --- |
| S | Forged provider webhooks; someone in the call issues commands as host | Webhook secret verification (`RECALL_WEBHOOK_SECRET`, 03-api.md); commands obeyed from any participant by design (`meeting/commands.py`) - pause/leave are safe-by-default commands | M |
| T | Injected meeting chat instructions | Chat treated as untrusted text; same guardrails apply to every action | M |
| R | Participants unaware of an AI participant | Disclosure on join, chat + spoken (`meeting/disclosure.py`, hard rule 10) | L |
| I | Meeting URLs/passcodes leak | Never logged (hard rule 12, `telemetry/redact.py` masks `meeting_url`); stored encrypted (`meeting_url_enc`, 02-database.md) | M: encryption and 24 h deletion not verified on main |
| D | Bot stuck in waiting rooms | `WAITING_ROOM_TIMEOUT_MIN`, `MEETING_MAX_MINUTES_DEFAULT` | L |
| E | Provider account takeover joins arbitrary meetings | Provider key in vault; egress via proxy `services` port | M |
Open items: verify webhook signature checks and URL encryption when the service lands; retention of meeting tables.

## 6. Integrations (`DemoAgent.Integrations` - not on main; PostProcessing Slack/email)
| | Threat | Mitigation | Residual |
| --- | --- | --- | --- |
| S | Forged OAuth callbacks / Slack commands | OAuth state + Slack signing secret (03-api.md) - not on main | M |
| T | Outbound webhook URLs redirected to internal hosts (SSRF) | Slack webhook hosts allowlisted, redirects disabled (`PostProcessing/Delivery/SlackWebhookNotifier.cs`, `SLACK_WEBHOOK_HOSTS`); egress proxy `services` port allows provider domains only | L |
| R | Disputed CRM writes | `crm_sync_status`/`crm_sync_detail` on briefs | L |
| I | OAuth tokens in DB or logs | Tokens in the secret store, DB holds `secret_ref` only (02-database.md) | L |
| D | Provider rate limits stall the queue | Retries with backoff (Polly) - not on main | M |
| E | Over-broad OAuth scopes | Minimal scopes per provider (design) | M |
Open items: review scopes and callback validation when task 3.3 merges.

## 7. Post-processing (`DemoAgent.PostProcessing`, ADR 0019)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Fake `SessionCompleted` messages | Broker credentials + NetworkPolicy; handler reloads data from the DB by id | L |
| T | Transcript artefact swapped for another session's | Only refs under the session's own folder are read (`Transcripts/TranscriptSource.IsOwnRef`) | L |
| R | Brief content disputed | Model, prompt version stored on the brief | L |
| I | Brief e-mails to the wrong recipients; PII in model prompts | Delivery targets from tenant config; brief prompt substitutes the transcript in a single pass, so its text is never expanded again (`Briefs/BriefPrompt.cs`) | M: PII redaction toggle before analytics not built |
| D | Large transcripts | `MaxTranscriptBytes` 5 MiB; LLM timeout 5-300 s | L |
| E | LLM output injecting HTML into e-mails | Brief schema validation (`Briefs/BriefSchema.cs`) + HTML-encoding of every value in e-mails (`Delivery/BriefRenderer.cs`) | L |
Open items: PII redaction toggle; retention jobs currently live in Core.Api (ADR 0028).

## 8. Ingestion (`DemoAgent.Ingestion` - not on main; ADR 0012 knowledge sources)
| | Threat | Mitigation | Residual |
| --- | --- | --- | --- |
| S | Crawling a look-alike domain | Source URLs registered by tenant admins only | M |
| T | Poisoned documents steer the agent (indirect prompt injection) | Chunks wrapped in `<untrusted_doc>`; hard rule 8 only governs claims, not actions; guardrails still apply | M |
| R | Unknown origin of a claim | Chunks keep `doc_uri` and content hash | L |
| I | SSRF via crawler; cross-tenant chunk retrieval | `UrlPolicy` at registration; proxy `services` port + `ingestionDomains`; RLS on `knowledge.chunks` | M: per-source crawl allowlist at the proxy not built |
| D | Huge or infinite sites | Crawl limits (design) | M |
| E | Parser exploits in uploaded files | Runs as non-root, read-only root, no SA token | M |
Open items: sandboxed parsing; per-source proxy allowlist.

## 9. Widget (`apps/widget`, ADR 0018)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Other sites embed a tenant's widget | Allowed origins per tenant checked server-side | M (Origin spoofable outside browsers) |
| T | Host page tampers with the widget DOM | Shadow DOM; no secrets in the widget | M: host page fully controls its own document |
| R | - | Session events | L |
| I | LiveKit token reuse | Visitor token minted per session for that session's room (ADR 0014) | M: token lifetime to be verified in the pen test |
| D | Session spam from one network | Rate limits + CAPTCHA after 3 sessions/hour (`Sessions/CaptchaPolicy.cs`) | M: no real CAPTCHA provider yet (fails closed outside dev) |
| E | XSS via agent text rendered in the widget | Agent and API text set with `textContent` only (`apps/widget/src/app/dom.ts`, ADR 0018) | L |
Open items: CAPTCHA provider adapter and widget challenge UI.

## 10. Stage page (`apps/stage`, ADR 0025)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Someone opens a stage URL for another session | Session-scoped media token in the stage URL (ADR 0025) | M: verify token scope and lifetime |
| T | Script injection into the page streamed into meetings | Strict CSP (`apps/stage/index.html`: `default-src 'self'`, no inline script) | L |
| I | Stage URL leaks a session's screen | URL handed only to the meeting provider; never logged (hard rule 12) | M |
| D | - | Static nginx, PDB, replicas | L |
| R/E | - | Non-root, read-only root; ingress only from Gateway | L |

## 11. Admin console (`apps/admin-console`, ADR 0020)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Phishing / token theft | OIDC authorization code + PKCE (`apps/admin-console/src/app/core/auth/auth.config.ts`) | M: no tenant SSO / MFA enforcement yet |
| T | XSS edits tenant config | Angular template escaping; no `innerHTML` bypass | L |
| R | Config changes without trace | Partial audit log (see Core.Api) | M |
| I | Tokens in browser storage | Tokens held by the OIDC client library in the browser | M |
| D | - | Static, cached | L |
| E | Role escalation in the UI | All checks enforced by Core.Api, UI hides only | L |
Open items: CSP header on the admin console nginx; tenant SSO.

## 12. Data stores (Postgres, Redis, RabbitMQ, object store, secret vault)
| | Threat | Mitigation today | Residual |
| --- | --- | --- | --- |
| S | Services using another service's DB role | Separate roles: app (RLS), migrator (owner), ops (BYPASSRLS, jobs only) (ADR 0011); credentials per Secret | L |
| T | Ops role misuse | Ops used only by reviewed code paths (`Data/OpsDataSource.cs`); audit_log append-only even for ops | M |
| R | - | Postgres PITR (07-infra-config.md section 3) | L |
| I | Data at rest; backups; Redis keys with session state | Managed encryption at rest; TLS ports in prod values; client IP stored only as keyed hash; retention job (ADR 0028) | M: Redis/RabbitMQ TLS depends on the managed service configuration |
| D | Partition or disk growth | Partition maintenance (`Data/PartitionMaintenanceService.cs`); retention | M: dropping old partitions not built |
| E | Vault access from any pod | CSI SecretProviderClass per Secret; workload identity (values) | M: per-service identities must be configured per cluster |

## 13. Cross-cutting open items (for the pen test brief)
1. Egress proxy per-session allowlist: writer + worker wiring (ADR 0028).
2. Admin SSO per tenant, MFA, RBAC enforcement audit, full config audit log.
3. PII redaction toggle for analytics; retention for partitions, unreferenced artefacts and meeting URLs.
4. CAPTCHA provider adapter and widget challenge UI.
5. mTLS between services; signed `AssignSession`; asymmetric worker tokens.
6. Edge WAF / DDoS protection in front of the ingress.
7. Red-team eval set run at 100% in CI (runner merge pending).
