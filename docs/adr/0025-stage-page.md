# 0025: Production stage page (task 2.2)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16

## Context
Task 2.2 completes 06-frontend.md section 2 on top of the task 0.8 page (ADR 0004): persona overlay with speaking
ring, captions bar, slide mode, paused pill, `stage_ready`, first frame within 2 s, plus a Playwright visual
regression test at 1280x720. WebRTC is blocked on the build machine, so the page cannot join a real LiveKit room in
tests.

## Decisions
1. **Evolved, not rewritten.** The pure helpers in `src/stage.ts` stay. The page is split into `src/state.ts`
   (immutable `StageState` + reducer), `src/app.ts` (`StageApp` controller: stage_ready with retry, captions, stage
   commands; depends only on the `StageRoom` / `StageView` / `StageClock` interfaces), `src/view.ts` (DOM, builds its
   own elements, text only via `textContent`), `src/livekit-room.ts` (the only module importing `livekit-client`,
   agent-participant filtering) and `src/main.ts` (wiring). CSS moved to `src/stage.css`.
2. **Stage protocol (assumption; the spec names the states but not the messages).** On the existing `stage` data
   topic the agent sends `persona`, `presence` and `slide` messages (payloads in 06-frontend.md section 2). The
   worker side (task 2.3 `set_presence`, task 2.4 `present_slides`) must publish these. Unknown or malformed
   messages are ignored. Persona name falls back to the agent participant's LiveKit `name` until a `persona`
   message arrives; default "Assistant". Speaking ring = LiveKit `ActiveSpeakersChanged` for the agent, no message.
3. **Slide URLs must be same-origin** (resolved against the page origin, http(s) only), matching the CSP
   `img-src 'self'`, so a message cannot make the page fetch a third-party URL. Task 2.4 must serve slide PNGs
   through the Gateway origin.
4. **Layout:** persona overlay 260x72 bottom-left (16 px inset); when captions are on it sits above the 80 px
   captions bar instead of overlapping it. Paused pill top-centre: "Paused - say '<name>, resume'". Avatar is the
   persona's initial in a 56 px circle (no image assets, so nothing external to load).
5. **`first_frame_ms` is measured from navigation start** (`performance.now()`), not from module evaluation as in
   task 0.8, so it is the number the "first frame within 2 s of load" rule talks about.
6. **Tests through a fake room.** `e2e/harness.html` + `e2e/harness.ts` run the real `StageApp`, `DomStageView` and
   CSS with an in-page `FakeStageRoom` whose product track is a canvas `captureStream` of a text-free fake product
   screen. The harness is built in production mode by `e2e/vite.e2e.config.ts` (output `dist-e2e/`, never part of
   the real build) and served by `vite preview`. The Playwright spec checks layout boxes, caption escaping, CSP
   violations (none allowed), stage_ready sent once, and `first_frame_ms <= 2000`.
7. **Per-platform screenshot baselines.** `snapshotPathTemplate` is `e2e/__screenshots__/{platform}/{arg}.png`;
   tolerance `maxDiffPixelRatio 0.01`, `threshold 0.2`. Windows (`win32`) baselines are committed from the build
   machine. Linux baselines are not: the CI job `stage-visual` runs with `UPDATE_MISSING_SNAPSHOTS=1` while
   `e2e/__screenshots__/linux/` is absent (writes baselines, the non-screenshot assertions still run) and uploads
   them as the `stage-screenshots` artifact. A human reviews and commits them; from then on CI compares.
   Regenerate locally with `npm run e2e:update`.

## Consequences
- Measured here (harness, 3 runs): first_frame_ms 238-418 ms, well under 2 s. The harness does not load
  `livekit-client` (~580 kB) or connect to a server, so the real page's time to first frame is not measured; it
  needs a LiveKit server and a real meeting bot (human step).
- Unit coverage (node --test) of `stage.ts`, `state.ts`, `app.ts`: 100 % lines. `view.ts` and the harness are
  covered by the Playwright test; `livekit-room.ts` and `main.ts` need a real room.
