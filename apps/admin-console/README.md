# apps/admin-console

**Purpose:** Angular admin console (standalone components, signals, OnPush, Angular Material). v0 screens:
sign-in (OIDC code + PKCE), Live (list), Sessions list and detail (replay synced to transcript, brief, events,
reasoning, qualification), Apps overview and product map JSON editor (validate, save draft, publish), Knowledge,
Personas. Decisions: `docs/adr/0020-admin-console-v0.md`.

**How to run:** `cd apps/admin-console && npm start` (http://localhost:4200). `/v1` is proxied to the Gateway on
`localhost:8080` (`proxy.conf.json`); sign-in goes to the fake IdP on `localhost:8081` (`docker compose up fake-idp`).

**How to test:**
- `npm run lint`: contract copy check, ESLint (angular-eslint), and `tsc` for app, unit tests and E2E.
- `npm test`: unit tests (Vitest through `ng test`) with coverage.
- `npm run e2e`: Playwright against `ng serve`; the IdP and the API are faked by route interception (`e2e/fakes.ts`).
- `npm run contracts`: refresh `src/app/core/api/map-request.schema.generated.json` after `make openapi`.
