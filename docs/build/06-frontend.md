# 06: Frontend (widget, stage page, admin console)

## 1. Widget (`apps/widget`)

### 1.1 Embed
```html
<script src="https://cdn.<domain>/widget/v1/widget.js" async
        data-key="pk_live_xxx" data-app="0193c6a1-..." data-position="bottom-right"
        data-label="See it live" data-language="auto" data-theme="auto"></script>
```
Programmatic API on `window.DemoAgent`: `open({prefill})`, `close()`, `on(event, cb)` with events
`ready`, `opened`, `session_started`, `lead_captured`, `booking_made`, `session_ended`, `error`.
URL trigger: `?demo=open` opens the modal on load. Link sessions: `https://demo.<domain>/d/<tenant-slug>/<token>`
serves a standalone page with the widget opened full-screen.

### 1.2 Bundle rules
- `widget.js` loader <= 15 KB gzipped: injects launcher, lazy-loads `widget-app.js` (<= 150 KB gzipped incl. livekit-client)
  on first hover/focus of the launcher or on `open()`.
- Everything inside a closed Shadow DOM root on a host element `<demo-agent-widget>`; CSS scoped; no globals except `window.DemoAgent`.
- No cookies; visitor id in `localStorage` key `da_vid` (falls back to memory if blocked).
- Supports last 2 versions of Chrome, Edge, Safari (macOS + iOS), Firefox. Mobile: full-screen modal, landscape suggested.

### 1.3 UI states and layout
| State | What the user sees |
| --- | --- |
| `idle` | Launcher pill (label + small waveform icon), bottom-right, 16 px margin |
| `intro` | Modal 960x640 (desktop) with persona avatar, one-line pitch, language picker, buttons "Start with voice" and "Chat instead"; privacy note with link |
| `connecting` | Spinner + "Opening <product>..." ; timeout 10 s -> `error` |
| `live` | Left 72%: product video (16:10, letterboxed). Right 28%: persona avatar with speaking ring, live captions (last 3 lines), text input, mic toggle, language selector, "Talk to a human", end button. Top bar: timer (mm:ss of max), recording dot if recording |
| `paused_no_mic` | If mic denied: banner "Mic blocked. You can type instead." chat mode continues |
| `ended` | Thank-you screen, summary of what was shown (from agent), "Book a call" button if booking link, "Restart" |
| `error` | Friendly message, retry button, fallback "Book a call" |
Keyboard: Tab order launcher -> modal controls; Esc closes with confirm; Space toggles mic when focus on mic button.
Captions always on; font 16 px; contrast >= 4.5:1. All controls have aria-labels. Respect `prefers-reduced-motion`.

### 1.4 Data flow
- `POST /v1/sessions` -> LiveKit `Room.connect(url, token)` -> publish mic (echoCancellation, noiseSuppression,
  autoGainControl true) -> subscribe `product` video track and agent audio track.
- Data channel topics: `captions` (agent -> widget: `{speaker, text, final}`), `chat` (both ways), `ui` (agent -> widget:
  `{type: "show_booking", url}` | `{type: "lead_form"}` | `{type: "end"}`), `telemetry` (widget -> agent: visibility, mic state).
- Reconnect: LiveKit auto-reconnect; show "Reconnecting..." after 1 s; end after 30 s disconnected.

## 2. Stage page (`apps/stage`)
- Route `/stage/<session_id>?t=<jwt>`; served by Gateway; JWT 2 h, scope `stage:view`.
- Layout 1280x720 fixed: product video full-frame (object-fit contain, black bars), bottom-left overlay 260x72: avatar circle
  56 px with speaking ring + persona display name + "AI assistant" badge; bottom captions bar (2 lines, 24 px font,
  semi-transparent black background) toggled by tenant setting (default on).
- Slide mode: full-frame slide image; small product thumbnail hidden.
- Paused mode: small pill "Paused - say '<name>, resume'".
- No external fonts (system font stack); all assets inlined or same-origin; must render first frame within 2 s of load.
- Plays agent audio from the LiveKit room (the provider captures page audio). Must not play any other audio.
- Health: posts `stage_ready` to the room data channel when the first video frame renders; worker waits for it before speaking.
- Data channel (ADR 0025), only messages from the agent participant are used: `captions` as in 1.4 (plus
  `lk.transcription` text streams); `stage` topic, agent -> stage: `{type: "persona", name}`,
  `{type: "presence", state: "active"|"paused"}`, `{type: "slide", deck_id, slide_index, url}` (`url` same-origin
  only; `slide_index: -1` returns to the product). Stage -> agent on `stage`: `{type: "stage_ready", first_frame_ms}`
  (ms since navigation start). Speaking ring follows LiveKit active-speaker events for the agent.

## 3. Admin console (`apps/admin-console`)

### 3.1 Navigation (left sidebar)
Home · Live · Sessions · Leads · Meetings · Apps (Product map, Playbooks, Forbidden actions, Test console) · Knowledge ·
Personas · Links · Integrations · Analytics · Settings (Team, Security, Usage & billing, Webhooks, API keys) · Audit log

### 3.2 Screens (fields and behaviour)
| Screen | Content | Key actions |
| --- | --- | --- |
| Home | Usage bar (minutes used/allowance, alert at 80%), today's sessions, hot leads, failing playbooks, unanswered questions top 5 | links into each list |
| Live | Grid of live sessions: thumbnail (2 fps from video), visitor/company, channel, language, elapsed, last utterance | Watch (silent viewer join), End session, (Phase 4) Whisper |
| Sessions list | Table: started, visitor, company, channel, language, duration, lead score chip, end reason, cost | Filters, search, export CSV |
| Session detail | Video player synced to transcript (click a line to seek); side panel tabs: Brief, Events (tool calls with ok/error), Reasoning (model, prompt version, per-turn latency), Qualification | Flag turn -> creates eval case; Re-send brief to CRM; Delete session |
| Leads | Table of visitors with latest brief: score, role, company, next step, sessions count; live signal feed on the right (lead captured, asked about pricing, booked) | Open brief, push to CRM |
| Meetings | Upcoming and past bots: platform icon, meeting title (if calendar), status chip (scheduled/joining/waiting room/in call/left/failed), persona | Send agent to meeting (form: URL, time, app, persona, buyer context, recording toggle), Leave, Pause |
| Apps > Overview | Base URL, allowlist editor (chips with glob validation), login method, test login button with screenshot result, zoom, viewport | Run explorer, Publish map |
| Apps > Product map | Left: page list (key, title, screenshot thumb, last seen). Middle: selected page screenshot with element boxes. Right: page fields + features on this page | Edit, add feature, mark element never-press, diff vs published, publish |
| Apps > Playbooks | Table: intent, status, success rate (runs), last run | Record (opens remote browser via LiveKit with click capture), edit steps (tool, args, narration, expect), test run with video result, publish |
| Apps > Forbidden actions | Rules table: kind, pattern (pretty), reason, enabled, hits (last 30 days) | Add/edit (admin only), test a URL/element against rules |
| Apps > Test console | Same UI as widget plus a right panel with live reasoning trace and observations | Start as buyer persona (role, language, scenario) |
| Knowledge | Sources table: type, URI/title, status, chunks, last ingested; search tester (query -> top chunks with scores) | Add URL/sitemap/file, re-ingest, delete |
| Personas | Name, title, avatar, voice (preview button per language), languages, tone, greeting, disclosure per language, qualification fields editor (key, question, required, order), booking link, max minutes | Save, preview voice |
| Links | Create personal link (prefill fields), bulk CSV, list with uses/expiry | Copy link, revoke |
| Integrations | Cards for HubSpot, Salesforce, Zoho, Freshsales, Dynamics, Slack, Email, Google Calendar, Outlook, Webhooks; each shows status + last error | Connect (OAuth), configure field mapping, test |
| Analytics | Date range; KPIs: sessions, completion rate, avg duration, meetings booked, demo-to-opportunity (if CRM connected); charts: sessions per day by channel, top features viewed, unanswered questions table, language split, outbound click-to-demo | Export |
| Settings | Team (invite, roles), Security (SSO config, allowed widget origins, retention days, recording defaults, PII redaction toggle), Usage & billing, Webhooks (endpoints, secret, delivery log), API keys | |
| Audit log | Who changed what, when, before/after diff | Filter, export |

### 3.3 Technical rules
- Angular standalone components, signals store per feature (`*.store.ts`), HTTP via generated OpenAPI client
  (`openapi-generator` typescript-angular) from `packages/contracts/schemas/api/openapi.json`. v0 uses typed hand-written
  services checked against `openapi.json` until the document describes responses (ADR 0020).
- Route guards by role; hide disallowed actions and also rely on API 403s.
- Real-time: SSE for Live and Leads feeds; LiveKit for watching sessions and the test console.
- i18n-ready (`@angular/localize`), English first.
- E2E tests with Playwright for: login, create app, edit map, publish, start test session, view session replay.
