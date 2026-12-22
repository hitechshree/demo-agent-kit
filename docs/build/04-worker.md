# 04: Agent worker (Python), detailed design

## 1. Worker lifecycle (state machine)

```
 starting -> warming -> ready -> assigned -> live -> ending -> exited
                 \-> failed (exit 1)        \-> failed (exit 1)
```
| State | Entry actions | Exit condition |
| --- | --- | --- |
| starting | load config, init OTel, connect RabbitMQ + Redis | connections OK (timeout 20 s, else failed) |
| warming | launch Chromium, create empty context, pre-load models' HTTP connections (TLS warm-up), warm TTS with a 1-word request | done (< 15 s) |
| ready | `SADD workers:ready:<region> <worker_id>`; heartbeat every 5 s (`WorkerHeartbeat`, Redis key `worker:<id>` TTL 15 s); consume `worker.<worker_id>` queue | AssignSession received |
| assigned | `SREM` from ready set; validate message; fetch credentials; reset sandbox; new browser context; login (or restore storage state); navigate to home page; join LiveKit room; publish video; start agent | all OK (budget 4 s) -> live; any failure -> report `session.failed`, exit |
| live | conversation loop | buyer left / end_session / caps / command |
| ending | stop speaking, closing line (if buyer still present), stop media, flush events, finalise recording, upload artefacts, send `SessionCompleted` | done (max 60 s) |
| exited | process exit 0; container is replaced by the orchestrator | |

Signals: SIGTERM in `ready` -> remove from set, exit; in `live` -> enter `ending` with reason `worker_error` after 10 s grace.

## 2. Browser runtime (`browser/runtime.py`)
- `playwright.chromium.launch(headless=True, args=[...])` args: `--disable-dev-shm-usage`, `--no-first-run`,
  `--disable-background-timer-throttling`, `--disable-renderer-backgrounding`, `--autoplay-policy=no-user-gesture-required`,
  `--force-device-scale-factor=1`. Do NOT pass `--no-sandbox` unless the container cannot run the sandbox (ADR).
- Context: `viewport = {width: app.viewport_width, height: app.viewport_height}`, `locale` = session language mapped to
  a UI locale only if the tenant enables it (default keep app default), `timezone_id` = tenant region default,
  `accept_downloads=False`, `record_video_dir` = None (we record via screencast), `service_workers='block'`.
- Zoom: if `zoom_percent != 100` apply via CDP `Emulation.setPageScaleFactor` or CSS zoom on `document.documentElement`
  (choose CDP; fall back to CSS), re-apply after each navigation.
- Event handlers: `page.on('dialog')` -> auto-dismiss `alert`, accept `confirm` ONLY if the triggering action passed
  guardrails and was not a forbidden kind, else dismiss; `context.on('page')` -> new tab: if URL allowed, bring the
  agent to it and close the old one, else close it and return `NAVIGATION_BLOCKED`; `page.on('download')` -> cancel.
- Route interception (`context.route('**/*')`): block requests matching forbidden `request` rules (return 403 locally,
  emit `guardrail.blocked`); block third-party analytics domains from a deny list to reduce noise (configurable).
- Egress (ADR 0044): Chromium is launched with a minimal allowlisted `env` (never the worker's secrets). With
  `EGRESS_PROXY_URL` set the context uses `proxy={server, username=session_id, password=AssignSession.egress_proxy_token}`
  (required outside local/dev/test); the route also refuses hosts resolving to private/loopback/link-local/ULA
  addresses (`BROWSER_BLOCK_PRIVATE_NETWORKS`, rule `private_address`).

## 3. Login (`browser/login.py`)
1. If Redis has `storage:<app_id>:<credential_version>` (encrypted, TTL 6 h), load it into the context and open base_url.
   If the resulting page matches a login heuristic (password field visible or URL matches `login_url_globs`), continue to step 2.
2. Password login: if `login_script` exists, replay it; else heuristic: find textbox by accessible name matching
   `(?i)email|user(name)?|login`, password field `input[type=password]`, submit button `(?i)sign in|log in|login|continue`.
   Type with `delay=0` (fast; not shown to buyer, video publishing starts after login).
3. SSO: replay the recorded SSO login script for the IdP (Okta, Azure AD, Google) with the test user; MFA is not supported,
   so the tenant must exempt the demo user (document it in onboarding).
4. Verify success: URL no longer matches login globs AND a known home-page element exists. Save storage state to Redis.
5. Failure -> `session.failed` with `LOGIN_FAILED`; alert tenant admins after 3 consecutive failures (Core.Api).
Credentials live only in local variables in this module; overwrite them after use. Never pass them to the LLM layer.

## 4. Observation builder (`browser/observation.py`)
Algorithm (target: < 150 ms on typical pages):
1. Get the accessibility tree via Playwright ARIA snapshot (`locator('body').aria_snapshot()` or CDP
   `Accessibility.getFullAXTree`; pick per Phase 0 ADR). Keep nodes whose role is interactive or structural:
   `button, link, textbox, searchbox, combobox, listbox, option, checkbox, radio, switch, tab, menuitem, slider,
   spinbutton, table, row(header only), heading(level<=3), dialog, alert, img(with name)`.
2. For each kept node resolve a DOM handle (backend node id via CDP) and compute bbox with `DOM.getBoxModel`.
   Drop nodes with zero area, `aria-hidden`, or fully clipped. Mark `in_viewport` if bbox intersects viewport.
3. Order: open dialogs first (modal focus), then in-viewport nodes in reading order (top-to-bottom, left-to-right
   with 8 px row tolerance), then off-screen nodes in document order.
4. Assign ids 1..N in that order, cap N=80 (`truncated=true` if capped). Keep a map `id -> ElementRef` (backend node id,
   role, name, frame id, bbox, locator candidates).
5. Tables: one element per table with `rows=N` and the first 3 column headers; rows are not listed unless the table is
   the only content (then the first 10 rows as `row "cell1 | cell2 | cell3"`).
6. Mark elements matching forbidden element rules with `blocked=true` (text form appends ` [blocked]`).
7. Detect page key: match `url` against map pages' `url_pattern` (convert `{id}` to `[^/]+`; most specific wins).
8. Iframes: include same-origin iframes (prefix names with frame title); cross-origin iframes listed as one element
   `iframe "<title>" (not interactive)`.
9. Return structured `Observation` + text form (01-contracts.md section 2). Cache the last observation; ids are valid
   only until the next observation.

## 5. Locator resolution (`browser/locators.py`)
For an `ElementRef`, try in order and use the first that resolves to exactly one visible element within 300 ms:
1. backend node id (CDP `DOM.resolveNode`) if still attached.
2. `page.get_by_role(role, name=name, exact=True)`.
3. `[data-demo="..."]`, `[data-testid="..."]` if the element had them.
4. Unique CSS path recorded at observation time.
5. Text locator for links/buttons: `get_by_text(name, exact=True)`.
If none resolves -> `ELEMENT_NOT_FOUND`. If several resolve -> pick the one whose bbox is closest to the recorded bbox.

## 6. Guardrails (`browser/guardrails.py`)
`check(action) -> Allow | Deny(rule_id, reason)`. Checks run in this order and stop at the first Deny:
1. Channel check (meeting-only tools).
2. Rate: > 10 actions in rolling 5 s -> `RATE_LIMITED`.
3. URL rules for `navigate` and for the predicted destination of links (`href` resolved): must match `url_allowlist`
   AND must not match any forbidden `url` rule.
4. Element rules for click/type/select/hover: element role + name (regex), `data-testid`, href, and the text of the
   nearest form's submit button for `type_text` with `submit=true`.
5. Built-in never-press heuristic (always on, tenant can add exceptions per element): names matching
   `(?i)\b(delete|remove|destroy|deactivate|cancel subscription|close account|pay now|purchase|transfer|send invite|invite user|reset password|log ?out|sign ?out)\b`.
6. `type_text` into `input[type=password]`, credit-card-like fields (`autocomplete=cc-*`) -> deny.
7. File inputs -> only via `upload_sample_file` (Phase 3 tool); deny otherwise.
Every deny emits `guardrail.blocked` and returns `FORBIDDEN` with a model-facing message.
Unit tests: one per rule kind + the heuristic list + allowlist edge cases (subdomains, query strings, fragments, encoded paths).

## 7. Action executor (`browser/executor.py`)
For each tool call:
1. Validate args against the JSON schema (`INVALID_ARGS` on failure).
2. Resolve element (section 5). Guardrail check (section 6).
3. Visual: `overlay.moveCursor(x, y, duration_ms)` where duration = clamp(distance_px * 0.6, 250, 700) ms
   (meeting mode: x1.3). Await the animation promise.
4. Act with Playwright: `click(timeout=3000)`, `fill()` for type_text unless the field is a rich editor
   (contenteditable) -> `press_sequentially(delay=25)`; meeting/widget typing is shown via `press_sequentially(delay=35)`
   for short text (<= 40 chars) so buyers see it typed, `fill()` for longer.
5. Settle (`browser/waits.py`): wait for `load` state if navigation started; then wait until no in-flight
   XHR/fetch for 300 ms (tracked by request/finished events, ignoring long-poll/websocket URLs) AND no DOM mutations for
   300 ms (MutationObserver injected), max 5 s -> `TIMEOUT` (still return the observation; page may be usable).
6. Detect `page_changed`: URL changed, or > 30% of top-level element ids changed, or a dialog opened/closed.
7. Return `ToolResult` (message <= 300 chars, describing what visibly happened, e.g. "Opened Reports. The table shows 8 regions.").

Overlay (`browser/overlay.js`, injected with `context.add_init_script`, re-attached on navigation):
- Fixed-position SVG cursor (24 px), z-index max, `pointer-events: none`.
- `moveCursor(x,y,ms)` with ease-in-out cubic; click ripple (circle expanding to 32 px, 300 ms, fades);
  `highlight(bbox,label,seconds)` = 2 px rounded rectangle in accent colour + label pill above; auto-scroll into view first.
- Must not change page layout or capture events; Shadow DOM root `#__demo_agent_overlay`.

## 8. Screencast (`browser/screencast.py`)
Per Phase 0 ADR (CDP `Page.startScreencast` with `format=jpeg, quality=80, maxWidth=1280, everyNthFrame=1` OR Xvfb +
ffmpeg). Convert frames to LiveKit `VideoFrame` (I420), publish track `product` at target 20 fps widget / 15 fps meeting,
simulcast off, bitrate cap 2.5 Mbps. If no new frame for 500 ms, re-publish the last frame (keep the track alive).
Record: write the same frames + mixed audio to MP4 (H.264 `veryfast`, CRF 26) for the recording artefact.

## 9. Agent loop (`agent/loop.py`)
Pseudo-code for one buyer turn:
```python
async def handle_turn(utterance: Utterance) -> None:
    turn = state.new_turn(utterance)
    if (pb := await playbooks.match(utterance.text, state)) and pb.score >= PLAYBOOK_MATCH_THRESHOLD:  # default 0.82 cosine
        await speak_bridge(pb.intro_line(state.language))
        result = await playbooks.run(pb, narrate=True)         # deterministic steps, LLM only for narration on failure
        if result.ok:
            await respond(llm_fast, extra_context=result.summary, allow_tools=False)  # wrap-up sentence + question
            return
        # fall through to free-form with failure context
    model = routing.choose(state)                              # fast by default; strong after 2 consecutive tool failures
    for step in range(MAX_TOOL_STEPS):                         # default 8
        msg = await llm.stream(model, prompts.build(state), tools=registry.for_channel(state.channel))
        # stream text to TTS as soon as the first sentence boundary is seen (speech starts before tools run)
        speech_task = tts.speak_stream(speech_filter.apply(msg.text_stream))
        if not msg.tool_calls:
            await speech_task
            break
        for call in msg.tool_calls:                            # execute sequentially, never in parallel
            res = await tools.execute(call)
            state.record(call, res)
            if res.error_code in ("FORBIDDEN", "NAVIGATION_BLOCKED"):
                routing.note_refusal()
        obs = await observation.build(with_screenshot=state.page_changed_since_last_image)
        state.set_observation(obs)
        await speech_task
    else:
        await speak(lines.too_many_steps(state.language))      # "Let me try a different way..." then ask a question
```
Rules:
- One tool at a time; the agent narrates before acting ("Let me open the reports"); max 8 tool steps per turn.
- Escalate to strong model when: 2 consecutive tool failures, playbook failed, or the request needs > 3 navigation steps
  (estimate: no page in map matches the requested feature). De-escalate after a successful turn.
- History: last 20 turns verbatim (user, assistant text, tool calls+results compacted to one line each); older turns
  replaced by a running summary updated every 10 turns by the fast model (prompt in 05-prompts.md).
- Context budget: system prompt <= 3k tokens; map excerpt <= 2k (current page + top 15 features by priority/audience);
  knowledge chunks <= 2.5k; history <= 6k; observation <= 2k. Trim in that reverse order when over budget.
- Screenshots: attach only when `page_changed` since the last screenshot or the model called `observe(with_screenshot=true)`;
  max 1 image per LLM call; 1280 px wide JPEG q70.

### 9.1 Playbook matching (`agent/playbooks.py`)
- Embed the buyer utterance (same model as `intent_embedding`), cosine similarity against published playbooks of the app;
  also check `trigger_phrases` with case-insensitive substring match (boost +0.05).
- Threshold 0.82 (configurable per tenant). Below threshold -> free-form.
- Execution: for each step, run the tool; verify `expect` (url_glob or element present); on failure: observe, ask the fast
  model for a one-step recovery using only the tools (max 2 recovery attempts per step), else abort with `PLAYBOOK_FAILED`.
- Update `runs`/`successes` counters via Core.Api at session end (not per step).

### 9.2 Speech filter (`agent/speech_filter.py`)
Applied to the streamed text before TTS, sentence by sentence:
1. Money/percentage/discount patterns (`[$₹€£]\s?\d`, `\d+\s?%`, `(?i)discount|free for|waive|special price|deal`)
   -> allowed only if the same number/phrase appears in a chunk retrieved in this turn; else replace the sentence with the
   "will confirm" line and emit `speech.filtered` + `open_question`.
2. Compliance/security claims (`(?i)SOC ?2|ISO ?27001|HIPAA|GDPR|DPDP|PCI|certified|compliant|encrypt`) -> same rule.
3. Strip markdown, URLs (say "I'll share the link in the chat" in meetings), bullet characters, emojis.
4. Max 3 sentences per uninterrupted agent turn unless the buyer asked for detail.

### 9.3 Qualification (`agent/qualification.py`)
- Fields from persona. The prompt asks at most one qualification question per 2 turns, never in the first turn after a
  question from the buyer is unanswered.
- `record_qualification` stores value + confidence; derived lead score preview updated live (for the Leads page).

## 10. Voice pipeline (`voice/`)
Cascaded (default, per Phase 0 ADR) using LiveKit Agents `AgentSession`:
- VAD: Silero. `min_speech_duration=0.08 s`, `min_silence_duration=0.45 s` (widget), `0.6 s` (meeting).
- Turn detection: LiveKit turn-detector model (multilingual) on top of VAD; `min_endpointing_delay=0.4 s`, `max_endpointing_delay=2.0 s`.
- STT: streaming, interim results on, language = session language or `multi` auto-detect when supported; 16 kHz mono input.
- TTS: streaming; start speaking at the first sentence boundary or 60 chars; voice/speed from persona.
- Barge-in: `allow_interruptions=True`, `min_interruption_duration=0.5 s`, `min_interruption_words=1` (meeting: 2 words).
  On interruption: stop TTS within 300 ms, mark `utterance.interrupted`, keep the browser state, pass the cut text to history.
- Fillers (`voice/fillers.py`): if no audio has been sent 900 ms after end-of-speech, play a short pre-generated filler
  in the session language ("Sure,", "Okay,", "Let me check,"). Pre-generate fillers at session start; never repeat the same
  filler twice in a row; max 1 filler per turn.
- Language (`voice/language.py`): detect language on each final transcript (STT language tag or fast LID model). Switch
  when 2 consecutive utterances (or 1 utterance >= 6 words) are in a new supported language: update STT language, TTS
  voice for that language, prompt variable `reply_language`; emit `language.switched`. Product/feature names never translated.
- Text chat: messages from the widget data channel go through the same `handle_turn`; reply is both spoken (unless muted)
  and sent as text.

## 11. Latency instrumentation (`telemetry/metrics.py`)
Spans per turn: `turn` (root) -> `vad.eos`, `stt.final`, `llm.first_token`, `tts.first_audio`, `tool.<name>`, `observe`.
Histograms (Prometheus via OTel): `voice_turn_latency_ms{channel}`, `llm_first_token_ms{model}`, `tts_first_audio_ms{provider}`,
`tool_duration_ms{tool,ok}`, `observation_build_ms`, `session_start_ms`. Counters: `tool_errors_total{code}`,
`guardrail_blocks_total{kind}`, `sessions_total{channel,end_reason}`. Emit `turn.latency` event per turn.

## 12. Meeting mode (`meeting/`)
### 12.1 Media path
- Stage page (apps/stage) subscribes to the LiveKit room and renders the product + agent audio; the provider bot loads it
  and streams it into the meeting. Meeting audio arrives via the provider's real-time websocket
  (`meeting/transport_ws.py`), per-participant PCM 16 kHz if available, else mixed audio + transcript with speaker names.
- Exclude the bot's own audio: drop frames whose participant id is the bot; for mixed audio, gate STT while the agent is
  speaking + 250 ms tail (echo guard), except barge-in detection uses the provider's speaker events.

### 12.2 Addressed-to-agent decision (`meeting/addressed.py`)
Speak when ANY is true:
1. Wake: transcript contains the agent name (fuzzy match, Levenshtein <= 1 on tokens; also common STT spellings configured
   per persona, e.g. "Eva", "Ava") within the first 5 words, or "hey <name>".
2. Follow-up: the agent spoke within the last 20 s AND the utterance is a question (ends with `?` in transcript or
   interrogative start) AND the classifier says addressed with confidence >= 0.7.
3. Handover: a participant marked as rep (host or tenant user email) says the agent's name + an imperative ("show", "open").
4. Direct mention in meeting chat (`@<name>` or name) -> reply in chat and/or voice.
Classifier: fast model, prompt in 05-prompts.md, input = last 6 utterances with speaker names + agent's last turn; output
JSON `{addressed, confidence, speaker, question}`; timeout 300 ms -> treat as not addressed. Emit `meeting.addressed_check`.
Never speak when two humans are mid-exchange (last 2 utterances from 2 different non-agent speakers within 4 s) unless rule 1 or 3.

### 12.3 Commands (`meeting/commands.py`), matched on any participant utterance after the agent name
| Phrase patterns (English; localised lists per language) | Action |
| --- | --- |
| pause, hold on, stop talking, be quiet | `set_presence(paused)`; reply "Sure, I'll wait." once |
| resume, continue, go ahead, you can continue | `set_presence(active)` |
| stop recording, don't record | stop recording immediately, post chat confirmation, flag session `recording_stopped_at` |
| leave, you can drop off, that's all, thank you <name> you can go | closing line, `leave_meeting` |
In `paused`, the agent keeps the screen, listens only for resume/leave commands, does not speak otherwise.

### 12.4 Disclosure
On `in_call`: post persona `disclosure_text[lang]` in chat (default: "Hi, I'm <name>, an AI assistant from <tenant>. I'll show
<product> live. This call is transcribed<, and recorded> for <tenant>. Say '<name>, stop recording' or remove me anytime.")
and speak a one-sentence version after the host's first utterance or 10 s, whichever first.

### 12.5 Slides
`present_slides(deck_id, slide_index)`: stage page switches to slide view (images pre-rendered from PDF at 1280x720 on upload);
`-1` returns to the product. Agent narrates each slide from its speaker notes (if present) + slide text.

### 12.5a Implementation notes (ADR 0038)
Transport protocol and reconnect, Hindi/English command files (`meeting/lines/<lang>.yaml`), participant sync through
Core.Api, question queue, participant-screenshare pause, 60-minute cap and leave-when-alone (30 s) are described in ADR 0038.
Session wiring: `session/meeting_runner.py` runs meeting mode for `channel = meeting`; addressed questions become
conversation turns, room audio never starts a turn, `present_slides` and opening slides use task 2.4's presenter (ADR 0038, 14-21).

### 12.6 Readability
Meeting sessions: zoom target app to max(app.zoom_percent, 125); cursor move duration x1.3; highlight label font 20 px;
wait 400 ms after each page change before narrating the result.

## 13. Cost accounting (`session/costs.py`)
Track per session: LLM input/output tokens per model, STT seconds, TTS characters, screenshots, worker seconds, meeting
minutes. Prices loaded from `config/prices.yaml` (versioned, maintained by us) -> `cost_usd` in `SessionCompleted`.

## 14. Errors and recovery
| Failure | Behaviour |
| --- | --- |
| LLM timeout (first token > 4 s) | retry once on fallback model of same tier; speak filler; if fails, apologise and ask buyer to repeat |
| LLM provider 5xx/429 | circuit breaker (5 failures/30 s) -> switch provider per `model_routing.fallbacks` |
| STT/TTS disconnect | reconnect with backoff (0.2, 0.5, 1, 2 s); if TTS down > 5 s, send replies as captions only and notify |
| Browser crash | relaunch context, restore storage state, navigate to last URL, say "One moment, reloading" |
| Login expired mid-session | re-login silently (section 3), retry last action once |
| Buyer silent 60 s | gentle prompt; 180 s idle -> closing line and end (`idle`) |
| Abuse (profanity/harassment classifier or 3 off-topic attempts) | one warning, then `end_session(abuse)` |

## 15. Explorer mode (Phase 3; same image, `MODE=explore`)
- BFS from home page; queue of (url, reach_steps). Visit cap 300 pages / 2 h; target ~150 pages per hour.
- On each page: observation; normalise URL to pattern (replace UUIDs, numeric ids, hashes with `{id}`); if pattern seen, skip
  deep exploration (sample max 2 instances per pattern).
- Expand: links, tabs, menu items, nav items within allowlist. Never click anything failing guardrails or the never-press
  heuristic; never submit forms (type nothing).
- For each new pattern: screenshot, key elements, purpose summary (fast model, prompt in 05-prompts.md), proposed page_key.
- Output: draft `product_maps` version with pages + proposed features (grouped by the strong model at the end) + proposed
  playbooks for the top 10 features, and a diff report against the published map.
