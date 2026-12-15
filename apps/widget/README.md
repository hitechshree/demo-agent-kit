# apps/widget

**Purpose:** Embeddable widget (06-frontend.md section 1, ADR 0018): `widget.js` loader (launcher, `window.DemoAgent`)
plus `widget-app.js` loaded on demand in a closed Shadow DOM; livekit-client in a lazy chunk.

```html
<script src="https://cdn.<domain>/widget/v1/widget.js" async data-key="pk_live_xxx" data-app="<app id>"
        data-position="bottom-right" data-label="See it live" data-language="auto" data-theme="auto"></script>
```
Optional: `data-api`, `data-languages`, `data-product`, `data-booking-url`, `data-privacy-url`. API:
`DemoAgent.open({prefill})`, `close()`, `on(event, cb)`; `?demo=open` opens on load.

**How to run:** `npm run dev` (host page on http://127.0.0.1:5173, values from the repo `.env`).
**Build:** `npm run build` -> `dist/`. **Size gate:** `npm run size` (budgets in `size-budget.json`).

**How to test:** `npm test` (Vitest + coverage), `npm run lint` (tsc), `npm run e2e` (Playwright with the fake room
and a fake session API, `e2e/server.ts`). The `dev/voice-test.html` page is the Phase 0 voice spike.
