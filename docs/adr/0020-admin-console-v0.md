# 0020: Admin console v0 (task 1.12)

Status: accepted
Date: 2026-12-16

## Context
Task 1.12 builds the first admin console (06-frontend.md section 3): OIDC sign-in, Sessions list and detail (replay
synced to the transcript, events, reasoning, brief), Apps overview with a product map JSON editor (validate,
publish), Personas, Knowledge and Live (list only), plus E2E tests for sign-in, publishing a map and viewing a
session. Core.Api exists (ADR 0012); briefs, recordings and transcripts are built in parallel by other tasks.

## Decisions
1. **Stack.** Angular 22.3 (latest stable), standalone components, signals, `inject()`, OnPush everywhere (enforced by
   angular-eslint), Angular Material 22 (M3 theme, system font, no web-font download), `strict` +
   `noUncheckedIndexedAccess` + `strictTemplates`. ESLint 10 with typescript-eslint `strictTypeChecked` and
   angular-eslint template accessibility rules; `no-explicit-any` and `no-non-null-assertion` are errors.
   `@angular/localize` is loaded and templates carry `i18n` markers (English only; extraction is not set up yet).
2. **Unit test runner: Vitest** through `ng test` (`@angular/build:unit-test`, jsdom). It is the Angular CLI default
   and stable in v21+. Coverage with `@vitest/coverage-v8`.
3. **HTTP client: hand-written, typed from the contract.** 06-frontend.md asks for an `openapi-generator`
   typescript-angular client. That generator needs Java (absent here) and the committed `openapi.json` describes
   request bodies but no response bodies, so a generated client would type every response as `unknown`. The console
   instead has small `*.api.ts` services per feature with types in `core/api/api.models.ts`: request types follow
   `components.schemas`, response types follow the C# records in Core.Api `Endpoints/`. `api.models.spec.ts` fails if a
   request type (and `SessionSummary`) gains or loses a property relative to `openapi.json`. Revisit when Core.Api
   emits response schemas.
4. **Same-origin API.** The console calls `/v1` on its own origin. `ng serve` proxies it to the Gateway
   (`proxy.conf.json`, `localhost:8080`); the container (unprivileged nginx, `nginx.conf`) proxies it to `gateway:8080`
   with buffering off for SSE. The Gateway needs no CORS rule for the console. Compose maps `4200:8080`.
5. **OIDC with `angular-auth-oidc-client` 22.0.3**: Authorization Code + PKCE, client `admin-console`, scope
   `openid profile email demoagent-api`, authority from `src/environments/environment.ts` (local: fake IdP at
   `http://localhost:8081`). The interceptor attaches the access token only to `/v1/` requests. The console user
   (`sub`, `email`, `role`, `tenant_id`) is read from id-token claims (the fake IdP client has
   `AlwaysIncludeUserClaimsInIdToken`); a token without a known role counts as signed out. Route guards and hidden
   actions follow the roles of 03-api.md (viewer read; editor edits drafts and knowledge; admin publishes, ends
   sessions, edits personas); the API's 403 stays the real check. **Silent renew is off in v0**: the fake IdP client
   allows no refresh token and iframe renew needs an extra silent-renew page; users sign in again when the token
   expires.
6. **No login bypass exists in any build.** E2E tests run the unmodified production build and fake the network
   instead: `e2e/fakes.ts` answers as the IdP (discovery, JWKS, authorize redirect, token endpoint) with id and access
   tokens signed by an RSA key generated per run, and checks PKCE (`S256`, `code_verifier`). `e2e/api-fake.ts` answers
   `/v1` from memory and rejects calls without the issued bearer token. Nothing test-only is compiled into the app, so
   there is nothing to guard by build configuration.
7. **Product map editor.** A JSON editor (textarea) of the import/export body (`notes`, `pages`, `features`). Validation
   runs on every edit, inline, by path (`features[0].page_keys`) and, for syntax errors, by line (click to select it):
   - the contract schema: `scripts/sync-contracts.mjs` copies `MapRequest` and its referenced schemas out of
     `openapi.json` into `src/app/core/api/map-request.schema.generated.json` (`npm run contracts`, also run by
     `make openapi`; `npm run lint` fails on drift). There is no separate product-map JSON Schema in
     `packages/contracts`; the OpenAPI `MapRequest` is the contract. The copy rewrites `oneOf` to `anyOf`: the .NET
     generator writes nullable `JsonElement` refs as `oneOf [null, {}]`, which rejects `null` although the API accepts it.
     Validated with Ajv 2020 (`strict: false`, formats off), lazily loaded with the editor route;
   - unknown properties are errors (stricter than the contract): the API ignores them, so a typo would be lost silently;
   - Core.Api `MapRequestValidator` rules (page_key format and uniqueness, lengths, priority 1-5, non-empty page_keys);
   - publish checks of `MapPublishRules` (at least one page, feature page_keys exist) as "publish blockers" that do not
     block saving a draft. Playbook page_keys are left to the API; its 400 field errors are shown in the same list.
   Saving a draft uses `If-Match` with the ETag; editing a published or archived version saves the next version with
   `If-None-Match: *` and navigates to it. Publish needs admin, a saved draft and no issues.
8. **Session replay.** Detail = `GET /v1/sessions/{id}` (`{session, brief, links}`) plus every event page
   (`GET .../events`, at most 20 pages of 500). Transcript lines are `utterance.final` events, positioned on the
   recording timeline by `ts - started_at`; clicking a line seeks the `<video>` (`links.recording`) and the line under
   the playhead is highlighted on `timeupdate`. Events tab joins `tool.call` with the next `tool.result` of the same
   tool in the turn and lists `guardrail.blocked`; Reasoning tab is per turn (model from `tool.call`, latency parts from
   `turn.latency`); Qualification comes from the brief, else the latest `qualification.recorded` per field. A missing
   recording or brief shows an empty state.
9. **Live** loads `GET /v1/sessions/live`, then reads `GET /v1/sessions/live/stream` with `fetch` (EventSource cannot
   send the bearer token) through a small SSE parser, and reconnects 5 s after the stream ends or fails.
10. **Sessions CSV export** is client-side from the loaded rows, without visitor emails, with formula-injection
    neutralised.

## Gaps (UI built against the documented shape; data missing or endpoint absent)
- Brief: shown when `briefs.body` exists (PostProcessing, other task). Recording/transcript/action-log links: Core.Api
  returns `null` until signed URLs exist (task 1.5 object store); the player shows an empty state.
- Prompt version per turn: no event carries it; the column reads `payload.prompt_version` if a later task adds it.
- Sessions list "cost" column, Live thumbnail and "last utterance": not in any response; omitted.
- Flag turn, re-send brief to CRM, delete session, watch live session: no endpoints yet; not shown.
- Knowledge search tester (`POST /v1/knowledge/search`) and file upload are not in v0 (search is not in Core.Api's
  OpenAPI; upload is a follow-up). Persona voice preview needs a TTS fake on the API side.
- Apps overview is read-only (allowlist editor, test login, explorer are later screens); create-app and edit-map
  E2E of 06-frontend.md 3.3 beyond "publish" are not covered.

## Assumptions
- The browser and the API see the same issuer. Locally the browser uses `http://localhost:8081` while Core.Api's
  `OIDC_AUTHORITY` is `http://fake-idp:8081`; tokens issued via `localhost` carry that issuer, so a full local
  end-to-end sign-in against the real API needs the two to agree (see the task report, "Needs a human").
- Role and tenant are id-token claims named `role` and `tenant_id`, as in the fake IdP users and Core.Api's JWT setup.
