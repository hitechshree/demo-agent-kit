# 0012: Core.Api REST endpoints (task 1.2)

Status: accepted (autonomous run, 2026-12-15)

## Context
Task 1.2 builds the Core.Api endpoints of docs/build/03-api.md sections 1, 3, 4.1–4.3 and 4.6 on the schema from
task 1.1 (ADR 0011). Some services the endpoints call do not exist yet (orchestrator 1.4, worker jobs 1.5/1.7,
ingestion 1.8), the spec leaves several details open, and an independent code review and security review found
issues that changed the design. This ADR records the choices.

## Decisions

1. **Minimal APIs, one static class per endpoint group** (`Endpoints/*Endpoints.cs`), FluentValidation through an
   endpoint filter, snake_case JSON, RFC 9457 problems with `type = https://errors.demoagent.dev/<code>`.
   Every validator stops a rule at its first failure (`CascadeMode.Stop`), so a missing collection is a 400, never a
   null dereference.
2. **Tenant resolution.** Signed-in calls: the `tenant_id` claim of a validated JWT (401 if missing or malformed).
   Anonymous `POST /v1/sessions`: the widget publishable key (new column `core.tenants.widget_key`, migration
   `WidgetKey`) or the share-link token hash, both looked up by the ops role before the tenant is known, then the
   tenant is set on the scope and RLS applies. A JWT of another tenant sent with a key or link is 403. No request
   body or query carries `tenant_id` (hard rule 7); a unit test asserts no OpenAPI path does either.
3. **Origin check is a browser control only.** Non-browser clients can send any `Origin`, so anonymous session
   creation is also rate limited: `WIDGET_RATE_LIMIT_PER_HOUR` (default 10) per client address, per instance, 429 with
   `Retry-After`. The Gateway (task 1.3) adds the Redis-wide limits of 03-api.md section 2. Quota stays the
   `hard_stop_at_allowance` check (402).
4. **Services not built yet** sit behind interfaces (`IWorkerAssigner`, `ISessionControl`, `IAgentJobs`,
   `IIngestionQueue`). The default `UnavailableServices` returns "no worker" (503 `no_capacity`, `Retry-After: 5`) or
   503 naming the task that provides it. Tests use fakes.
5. **Session creation** records the link use, the visitor, the session and `session.requested` in one transaction,
   in FK order (the model has no navigations, so EF does not order inserts). Worker assignment has a 3 s timeout; if
   it fails or times out the session becomes `failed` and the link use is given back. Status changes only apply to a
   session still `requested`.
6. **Visitors from anonymous input are never trusted.** An existing visitor's name and company are not changed by a
   new session; on a link, the tenant's prefill wins over the caller's fields. Insert is race-free with
   `ON CONFLICT (tenant_id, email)`.
7. **Default persona** is the tenant's earliest persona until the persona per app/link setting exists.
8. **Product maps.** A version is created with `PUT .../maps/{version}` and `If-None-Match: *` (version must be the
   next one) or with `POST .../maps/import`; an existing draft is changed only with `If-Match`. The ETag is a hash of
   the content (version, status, notes, pages, features in a stable order). The check runs inside the write
   transaction under `SELECT ... FOR UPDATE`, so concurrent editors cannot both win and a map published meanwhile is
   not rewritten. `If-Match` accepts `*`, lists and weak tags (RFC 9110). Publish archives the previous published
   version, marks the app `ready` and is audited.
9. **Playbook steps** are validated against the typed tools only; keys like `selector`, `xpath`, `script` or
   `coordinates` are rejected anywhere in a step (hard rule 1). Editing a published playbook returns it to draft.
10. **Credentials** go to `ISecretStore` only; responses expose `has_credentials`, audit entries carry no values.
    The file secret store is plaintext, so Core.Api refuses to start with it outside `local`, `dev` and `test`
    (`DEPLOYMENT_ENVIRONMENT`; unset counts as production). It writes owner-only files (0600 on Unix).
11. **URLs the platform will fetch** (`base_url`, `url_allowlist`, `reset_hook_url`, knowledge `uri`) must be public
    https outside dev: no loopback, private, link-local, CGNAT or single-label hosts, no credentials in the URL, and
    allowlist globs need a concrete host (`*.` prefix at most). This is a registration filter; the crawler, worker
    and hook caller must re-check the resolved address at fetch time and refuse redirects (tasks 1.5, 1.8).
12. **Knowledge.** Editing a source keeps its ingestion state; ingest marks it `pending` atomically (409 while
    `ingesting`) and resets the status if enqueueing fails; jobs must be idempotent per source. An upload that cannot
    be saved or queued leaves no row and no file. Search (`/v1/knowledge/search`) is task 1.8.
13. **Share links**: 32 random bytes, SHA-256 stored, use counted with a conditional update. `PUBLIC_BASE_URL` is
    required outside dev.
14. **Privacy.** `delete-visitor` (admin) deletes at once (inside the 24 h the spec allows): briefs, session events,
    the visitor, link prefills naming the email, and the sessions' user agent and address hash; sessions stay without
    a visitor so usage remains countable. Recordings and transcripts in object storage are deleted by post-processing
    (task 1.11). `export-visitor` is owner only; besides the spec's `GET ?email=`, `POST` with the email in the body
    keeps it out of access logs. The client address is stored only as an HMAC with `IP_HASH_KEY`.
15. **Roles**: viewer reads; editor writes maps, playbooks, knowledge and links; admin manages apps, credentials,
    personas, forbidden rules, publishing, ending sessions and visitor deletion; owner exports visitor data. Viewers
    can see visitor names and emails in the session list (needed to work leads).
16. **Session paging** uses opaque `(requested_at, id)` cursors; the event list's `next_after` is an `(ts, id)` cursor
    (a plain timestamp is still accepted for `after=`).
17. **OpenAPI** is generated by ASP.NET Core and committed at `packages/contracts/schemas/api/openapi.json`;
    `OpenApiDocumentTests` fails CI on drift, `make openapi` regenerates it.
18. **JWT**: asymmetric algorithms only; HTTPS metadata required outside dev.

## Consequences
- The API can be exercised end to end before the orchestrator, worker jobs and ingestion exist; those calls return
  503 until their tasks replace the defaults.
- Rate limiting per instance is weaker than the Gateway's shared limit; both are needed.
- URL rules block private targets in production; a tenant whose app is only on a private network needs a different
  connectivity design (open question).

## Open questions
- Should viewers see visitor emails, or should the list mask them for viewers?
- Private-network target apps (decision 11).
