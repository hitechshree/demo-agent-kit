# 0003: Screen capture for the `product` track (task 0.7)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-15

## Context
The worker streams the browser it drives to the buyer as the LiveKit video track `product` (04-worker section 8):
20 fps for the widget, 15 fps in meetings, simulcast off, 2.5 Mbps cap, and the last frame is sent again when the
screen has not changed for 500 ms. The spec allows two capture methods: Chromium's CDP `Page.startScreencast`, or
Chromium headed on an Xvfb display captured by ffmpeg. Task 0.7 asks for both and a measurement at 1280x800:
at least 15 fps sustained and under 400 ms glass-to-glass delay.

## Decisions
1. **Both sources behind one small interface** (`FrameSource`: `start`, `frames`, `stop`) in
   `browser/screencast.py`, so the publisher and later the MP4 recorder do not care where frames come from.
   - `CdpScreencast` uses a Playwright CDP session on the page: JPEG quality 80, max 1280x800, every frame.
     Each frame is acknowledged as soon as it arrives (Chromium sends the next frame only after an ack), JPEG is
     decoded to RGBA with Pillow in a worker thread, and LiveKit converts RGBA to I420. When decoding falls
     behind, the oldest waiting frame is dropped (backlog 2): a live view wants the newest screen.
   - `XvfbCapture` runs `ffmpeg -f x11grab ... -pix_fmt yuv420p -f rawvideo pipe:1` and reads whole I420
     frames, so no conversion is needed. Chromium runs headed on that display in kiosk mode at the viewport
     size (`BrowserRuntime.start(display=...)`). Linux only.
2. **CDP is the default source.** It works headless on every OS the worker and the tests run on, needs no extra
   packages in the worker image, and only sends frames when the page repaints (no work for a static screen).
   Xvfb stays available as the fallback if a tenant app renders something the screencast misses (for example
   hardware-accelerated canvas) or if CDP frame rate proves too low on the production node size.
3. **`ScreenPublisher`** feeds the `rtc.VideoSource`: it keeps only the newest frame, sends at most `fps` frames
   per second, and sends the last frame again after 500 ms without a new one. Frame conversion runs in a worker
   thread. The track is published as a screen share (`SOURCE_SCREENSHARE`, `is_screencast=True` so the encoder
   favours sharpness over motion), no simulcast, `max_bitrate` 2.5 Mbps and `max_framerate` = fps.
4. **Delay is measured from pixels, not logs.** The fixture app's dev-flag overlay (`FIXTURE_TS_OVERLAY=1` or
   `?overlay=ts`) paints, on every animation frame, the page's `Date.now()` as digits for people and as a strip
   of 34 black/white 12 px cells for code (white and black calibration cells, then the low 32 bits). The bench
   (`spikes/screen_bench.py`) reads that strip from every frame it publishes, so delay = when the frame reached
   a point in the pipeline minus when the page painted it. Browser and worker share one clock on one machine.
   The strip survives JPEG quality 80 and the I420 conversion (unit-tested).
5. **No new environment variables** for this spike. The fps targets, keep-alive and bitrate are constants in
   `browser/screencast.py` until Phase 1 wires the track into a real session.

## Consequences
- Measured (docs/spikes/screen.md, local mode): CDP at 1280x800 sustains 21.3 fps (20 fps cap) with p99 70 ms from
  page paint to the LiveKit video source, on a static page and while navigating every 2 s. Both task targets
  (>= 15 fps, < 400 ms) are met up to the video source.
- What the bench measures here ends at the LiveKit video source. WebRTC encode, network, jitter buffer and decode
  in the viewer are not included, because WebRTC is blocked on this laptop (BLOCKERS.md B-003). Typical
  values for that leg on a LAN are tens of milliseconds plus the jitter buffer; HUMAN-TODO lists the in-room
  check with the overlay visible to a person.
- The Xvfb source cannot be measured on Windows. It is unit-tested (command line, I420 framing) and the bench
  runs it automatically on Linux when `Xvfb` and `ffmpeg` are present.
- MP4 recording (H.264 veryfast CRF 26) is not part of this spike; it will consume the same `FrameSource`.
