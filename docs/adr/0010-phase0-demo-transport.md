# 0010: Phase 0 demo runs over a local WebSocket instead of a LiveKit room (task 0.10)

- Status: accepted for Phase 0 only (autonomous build; awaiting human review)
- Date: 2026-12-22

## Context
Task 0.10 wires the voice pipeline, the browser agent and the screencast into one runnable spike. The production
path is a LiveKit room: the widget publishes the buyer's microphone, the worker publishes the `product` video
track and its voice. On the build laptop the firewall blocks WebRTC (BLOCKERS B-003), so a room cannot carry
media here. The user decided to keep building on this laptop.

## Decision
1. `demo_agent/spikes/demo_server.py` serves a test page (`apps/widget/dev/demo-test.html`) and one WebSocket
   per session on 127.0.0.1. Up: 16 kHz mono PCM16 microphone audio and typed messages. Down: JPEG screen frames
   (CDP screencast, at most 10 fps: `SCREEN_FPS = 10` at `demo_server.py` line 64, enforced in
   `_stream_screen` at line 333, which also skips frames while 20 messages wait), the agent's PCM16 voice at
   real-time pace, captions, agent state, barge-in `clear`, and a content-free `guardrail` notice.
2. Everything behind the transport is the production code path: `assemble_session` (VAD, STT, turn detection,
   TTS, fillers), `AgentLoop` with the typed tools, `ActionExecutor` + `Guardrails`, `CdpScreencast`. The agent
   loop is plugged into LiveKit Agents as its LLM through `voice/agent_bridge.py`, so the voice session decides
   *when* to answer and the agent loop decides *what* to do and say. Preemptive generation is off because tool
   calls act on the product.
3. Safety: binds 127.0.0.1 only; the WebSocket accepts only its own page's `Origin`; one session at a time (hard
   rule 6); credentials come from the file secret store and never reach the page; captions are rendered with
   `textContent`.
4. The 3-minute recording (`spikes/demo_record.py`) plays scripted buyer lines (Kokoro voice) into the page,
   records the page with Playwright, mixes buyer and agent audio by timestamp, and muxes both into
   `docs/spikes/demo.mp4` (git-ignored).

## Consequences
- Transport latency, jitter, echo cancellation and the widget's real LiveKit client are not exercised. The
  in-room check is a HUMAN-TODO item on a network that allows WebRTC.
- This server is a spike tool, not product code; the Phase 1 widget work replaces it with the LiveKit path.
