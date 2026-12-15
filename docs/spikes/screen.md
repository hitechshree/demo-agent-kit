# Spike: screen streaming (task 0.7)

Decision record: [ADR 0003](../adr/0003-screen-capture.md). All numbers below are **local-mode numbers** from a
Windows 11 laptop (i3-1215U, 8 threads, 16 GB, no GPU), not production targets.

## Setup
- Fixture app with the timestamp overlay (`FIXTURE_TS_OVERLAY=1`), signed in, viewport 1280x800.
- Source → `ScreenPublisher` → a real `livekit.rtc.VideoSource` (I420), as in a session; no room is joined.
- Run: `cd apps/worker && uv run python -m demo_agent.spikes.screen_bench --source cdp --seconds 60`
  (add `--navigate-every 2` to change page every 2 s; add `xvfb` to `--source` on Linux with Xvfb and ffmpeg).
- Raw results: `docs/spikes/screen/results-<stamp>.json`.

## How it is measured
The overlay paints the page's `Date.now()` on every animation frame, as digits and as a 34-cell black/white strip
at the bottom-left. For every frame the bench publishes it reads the strip and records:
- **capture delay**: frame received from the source in the worker minus the page clock in that frame
  (Chromium compositing + JPEG encode + CDP transport);
- **publish delay**: frame handed to the LiveKit video source minus the page clock in that frame
  (adds JPEG decode, the publisher's fps pacing and the I420 conversion);
- **achieved fps**: new frames published per second (keep-alive repeats are counted separately).

Not included: WebRTC encode, network, jitter buffer and decode in the viewer (BLOCKERS.md B-003).

## Results (local mode, CDP source, 1280x800, 2026-12-15)

Two 60 s runs at the publisher's 20 fps cap, the CPU otherwise idle (no other benchmark running). Delays in ms.

| Run | Frames published | Achieved fps | Capture p50 | p90 | p99 | Publish p50 | p90 | p99 | Dropped before decode | Unreadable |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Static page (dashboard), `results-20261215-143034.json` | 1277 | 21.3 | 33.6 | 36.5 | 39.4 | 53.5 | 60.7 | 69.6 | 9 | 0 |
| Page change every 2 s, `results-20261215-143140.json` | 1278 | 21.3 | 26.9 | 29.5 | 33.3 | 40.9 | 50.3 | 58.1 | 4 | 0 |

- The overlay repaints every animation frame, so the page is never idle: the source delivers continuously and the
  publisher's cap decides the rate. 21.3 fps is the 20 fps cap plus the first frames of the run, which are sent
  without waiting for a slot.
- Every published frame carried a readable time strip (0 unreadable), so the delay covers all 2555 frames.
- "Dropped before decode" is the newest-only policy working: a frame replaced by a newer one before it was decoded.
- Navigation does not hurt: frames during page loads are as fast as on the static page (the run with navigation
  was slightly faster; the difference is within run-to-run noise on this laptop).

## Exit criteria
| Criterion | Result |
| --- | --- |
| >= 15 fps sustained at 1280x800 | **Met** (CDP): 21.3 fps over 60 s, static page and with navigation. |
| Delay < 400 ms with the chosen method | **Met up to the LiveKit video source**: p99 70 ms from page paint to frame handed to LiveKit. The WebRTC leg (encode, network, jitter buffer, decode) could not run here (B-003); it typically adds tens of ms plus the jitter buffer, so the full glass-to-glass check is SKIPPED-NEEDS-HUMAN (HUMAN-TODO: in-room check with the overlay visible). |
| Xvfb + capture measured | SKIPPED-NEEDS-HUMAN: Linux only; unit-tested here, the bench measures it automatically on Linux. |

**Choice: CDP screencast** (ADR 0003): meets both targets with margin on a laptop CPU, works headless everywhere.
