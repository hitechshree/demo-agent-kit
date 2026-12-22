# apps/stage

**Purpose:** Stage page streamed into meetings as the bot's screen (TypeScript + Vite, LiveKit client). See
docs/build/06-frontend.md section 2 and ADR 0004 / 0025.

**How to run:** `cd apps/stage && npm run dev`

**How to test:**
- `npm test`: unit tests (node --test) with coverage of `stage.ts`, `state.ts`, `app.ts`.
- `npm run e2e`: Playwright visual regression and render-time test at 1280x720 against `e2e/harness.html` (fake
  room). Needs `npx playwright install chromium` once. Baselines are per platform in `e2e/__screenshots__/<platform>/`;
  `npm run e2e:update` rewrites them, `UPDATE_MISSING_SNAPSHOTS=1 npm run e2e` writes only missing ones.
