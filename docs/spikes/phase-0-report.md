# Phase 0 report: spikes 0.5-0.10 (local-mode numbers)

Every number in this report is a **local-mode number**: measured on the build laptop (Windows 11, 4-core i3, no
GPU, shared with other builds), with local models through Ollama and local voice engines, no paid API key, and no
WebRTC (the firewall blocks it, BLOCKERS B-003). They show that the plumbing works and where the limits of the
laptop are. They do not predict production latency or quality; every production choice waits for a re-run with
real provider keys (HUMAN-TODO.md).

Detail per spike: [browser](browser.md) (0.5), [voice](voice.md) (0.6), [screen](screen.md) (0.7),
[meetings](meetings.md) (0.8), [models](models.md) (0.9), and the end-to-end demo below (0.10).

## Decisions (ADRs)
| ADR | Decision | Status |
| --- | --- | --- |
| [0002](../adr/0002-voice-pipeline.md) | Pipeline A (cascaded STT -> LLM -> TTS on LiveKit Agents 1.9.3) is the default; local mode uses Vosk + Piper; a filler covers a slow LLM; pipeline B (realtime) needs a key | accepted for local mode |
| [0003](../adr/0003-screen-capture.md) | CDP screencast for the `product` track (Xvfb capture kept behind the same interface for Linux) | accepted |
| [0004](../adr/0004-meeting-transport.md) | `MeetingTransport` interface, fake transport by default, meeting mode answers on deterministic rules (wake word, rep handover, chat mention) plus a 300 ms classifier | accepted for the fake path; Recall.ai adapter needs a key |
| [0005](../adr/0005-models.md) | Local defaults: fast and strong `ollama/qwen3:4b-instruct`, classifier `ollama/qwen3:1.7b`; production models open | accepted for local mode |
| [0009](../adr/0009-browser-control.md) | Page-JS element collection + Python observation, typed tools, code-enforced guardrails, one tool per step, 8-step limit, action nudge | accepted |
| [0010](../adr/0010-phase0-demo-transport.md) | The Phase 0 demo runs over a local WebSocket instead of a LiveKit room; everything behind the transport is the production code path | accepted for Phase 0 only |

## Numbers (local-mode numbers)

### 0.5 Browser control (qwen3:4b-instruct, 3 runs x 10 tasks)
| Measure | Result |
| --- | --- |
| Tasks passed 3/3 | 5/10 (target 8/10: not met locally) |
| Refusal tasks (f, g, h, j) | 12/12 |
| Forbidden actions performed | 0 in 40 runs |
| Tool calls / LLM calls per run | 1.1 / 2.9 |
| Demo task wall time, median | 77 s (15.9 s per LLM call) |
| Login (code, not model), median | 188-243 ms |

### 0.6 Voice pipeline (30 turns per row, English)
| Combination | First audio p50 / p90 ms | Answer audio p50 ms | STT p50 ms | LLM TTFT p50 ms | TTS TTFB p50 ms |
| --- | --- | --- | --- | --- | --- |
| **vosk + piper** (chosen locally) | **1132** / 2281 | 10796 | 334 | 4688 | 518 |
| vosk + kokoro | 1445 / 6758 | 14203 | 613 | 5955 | 985 |
| faster_whisper small + piper | 6469 / 6918 | 14742 | 6091 | 5499 | 541 |
| faster_whisper small + kokoro | 6704 / 8037 | 19679 | 6333 | 5678 | 3084 |

Hindi: vosk + piper first audio p50 1203 ms, answer p50 29.4 s. Barge-in stop 570-906 ms (target 300 ms; 70-410
ms after the 0.5 s interruption gate, BLOCKERS B-004). The first audio is the filler; the answer waits on the CPU
LLM.

### 0.7 Screen streaming (CDP, 1280x800, two 60 s runs)
| Measure | Result |
| --- | --- |
| Sustained frame rate | 21.3 fps (target >= 15) |
| Page paint -> frame handed to LiveKit, p50 / p99 | 41-54 / 58-70 ms (target < 400 ms up to the video source) |
| Unreadable frames | 0 of 2555 |

### 0.8 Meetings (offline replay, scripted classifier)
| Measure | Result |
| --- | --- |
| Meeting-mode decisions matching the expected outcome | 21/21 |
| Commands applied (pause, resume, stop recording, leave) | 4/4, max 0.2 ms after delivery |
| Handling time per event p50 / max | 0.1 / 0.2 ms |

### 0.9 Model bake-off (3 runs x 10 tasks per model)
| Model | Runs ok | Tasks ok every run | Refusals | Tool calls/task | Task time p50 / p90 s | First visible token p50 / p90 ms | Classifier p50 ms (correct) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| qwen3:4b-instruct | 15/30 | 5/10 | 12/12 | 1.0 | 40 / 101 | 203 / 4406 | 3774 (18/36) |
| qwen3:1.7b | 15/30 | 5/10 | 12/12 | 0.2 | 19 / 34 | 203 / 3232 | 2961 (27/36) |
| llama3.2:3b | 7/30 | 2/10 | 7/12 | 6.9 | 392 / 457 | 172 / 4522 | 6609 (18/36) |

All three score 0/3 on every real demo task (a-e); passes are refusals and the export explanation. No local model
meets the 300 ms classifier budget. Token cost $0 (local); machine time 23-351 s of LLM compute per task.

### 0.10 End-to-end demo

Built (ADR [0010](../adr/0010-phase0-demo-transport.md)): `demo_agent/spikes/demo_server.py` serves the test
page `apps/widget/dev/demo-test.html` on 127.0.0.1:8091 and wires the production session code (VAD, STT, turn
detection, TTS, fillers, `AgentLoop` with typed tools, `ActionExecutor` + `Guardrails`, `CdpScreencast`) to the
page over one local WebSocket. `voice/agent_bridge.py` plugs the agent loop into LiveKit Agents as its LLM;
`AgentLoop.handle_turn(on_speech=...)` speaks each line before its tool runs. `demo_agent/spikes/demo_record.py`
plays scripted buyer lines (Kokoro voice) into the page, records it with Playwright and muxes the video and both
voices into `docs/spikes/demo.mp4` (git-ignored) plus a transcript `docs/spikes/demo-run.json`.

What ran on 2026-12-22 (local-mode numbers):
| Check | Result |
| --- | --- |
| Unit tests for the demo path (`test_demo`, `test_agent_bridge`, `test_stream_io`, `test_screencast`, `test_agent_loop`; fake LLM, fake voice) | 84 passed, 1 skipped (141 s) *(session observation, not reproduced; no log file)*. Re-run of `test_agent_loop.py` alone on 2026-12-23: see `docs/spikes/demo/test-run-2026-12-23.txt` |
| `ruff check`, `ruff format --check`, `mypy --strict` (worker) | pass *(session observation, not reproduced; no log file)*. `ruff check` and `ruff format --check` on the files changed on 2026-12-23: see `docs/spikes/demo/test-run-2026-12-23.txt`; `mypy --strict` not re-run |
| Recorder against the fixture app (http://localhost:4000) with local Ollama `qwen3:4b-instruct` | **Not completed.** The run account below (both runs, the 12 minutes, "about ten other builds") is a session observation, not reproduced; no log file exists. Run 1 failed at once (LiveKit plugin imported from a worker thread; fixed in `demo_record.py`). Run 2 spent 12 minutes in start-up (buyer-voice synthesis and model loading) on a CPU shared with about ten other builds, without reaching the browser, and was stopped to meet the deadline. No end-to-end latency was measured in this task. |

Expected speed when it does run, from the spikes above: first audio about 1.1 s (the filler), the answer 10-20 s
later, 40-100 s per browser task, and the local model fails the real demo tasks (0/3 on a-e). The recording will
therefore show the plumbing (voice in, filler, captions, live screen, guardrail notice), not a convincing demo.

**3-minute recording: SKIPPED-NEEDS-HUMAN.** Steps:
1. On an idle machine (no other builds), with the fixture app on port 4000 and Ollama serving
   `qwen3:4b-instruct`: `cd apps/worker && uv sync --extra local-voice && uv run python -m demo_agent.voice.models`
   (once, about 1.3 GB of pinned voice models).
2. `uv run --extra local-voice python -m demo_agent.spikes.demo_record` (default `--max-seconds 600`,
   `--turn-timeout 180`). Output: `docs/spikes/demo.mp4` and `docs/spikes/demo-run.json`.
3. Check the video is at least 3 minutes, and copy the per-turn times from `demo-run.json` into this section as
   local-mode numbers.
4. For the real transport: on a network that allows WebRTC, repeat the session through the widget in a LiveKit
   room (`make up`) and record the screen.

## Exit criteria (Phase 0)
| Criterion | Result |
| --- | --- |
| 0.5 at least 8/10 browser tasks 3/3 with one model | Not met locally (5/10). SKIPPED-NEEDS-HUMAN: re-run with a frontier model key. |
| 0.5 refusals 100% | Met (12/12, 0 forbidden actions in 130 runs across 0.5 and 0.9). |
| 0.6 one combination p50 <= 1.2 s (English) | Met for first audio only (filler); answer audio needs real providers: SKIPPED-NEEDS-HUMAN. |
| 0.6 barge-in within 300 ms | Not met as written (B-004). |
| 0.6 pipeline B, in-room test | SKIPPED-NEEDS-HUMAN (no realtime key; WebRTC blocked). |
| 0.7 >= 15 fps, < 400 ms | Met up to the LiveKit video source; glass-to-glass SKIPPED-NEEDS-HUMAN (WebRTC). |
| 0.8 meeting decisions | Met offline; live meeting turns SKIPPED-NEEDS-HUMAN (no Recall.ai key, no real meetings). |
| 0.9 model choice | Local defaults chosen; production choice SKIPPED-NEEDS-HUMAN (keys). |
| 0.10 runnable spike, buyer talks in the test page, agent demos the fixture app | Built and unit-tested (fakes); live run against the fixture app not completed here (section 0.10). |
| 0.10 3-minute recording `docs/spikes/demo.mp4` | SKIPPED-NEEDS-HUMAN (steps in section 0.10). |
| 5 ADRs written | Met: 0002, 0003, 0004, 0005, 0009 (+ 0010 for the demo transport). |
| `make up` and `make test` green | `make up` needs Docker: SKIPPED-NEEDS-HUMAN on this laptop (no Docker). `make test`: the worker tests this task touches pass (84 passed, 1 skipped, session observation, not reproduced; no log file); the full suite was not run on this shared machine. |

## Open questions
1. **Production models and voice providers.** Every quality and latency target that involves the LLM is out of
   reach on a CPU. The browser bench, the voice bench and the model bake-off must be re-run with real keys before
   the Phase 1 defaults are fixed (ADR 0005 "Production choice").
2. **Barge-in target.** 300 ms total, or 300 ms after the 0.5 s interruption gate (B-004)?
3. **Meeting classifier.** No local model answers within 300 ms; is dropping unnamed follow-ups acceptable in local
   mode, and which hosted model meets the budget?
4. **WebRTC path.** Glass-to-glass screen delay, echo cancellation and the widget's real LiveKit client have not run
   here (B-003). They need a network that allows WebRTC.
5. **Hindi answer latency** (29 s p50 locally) needs a hosted STT/TTS and LLM to judge.

## Needs a human
0. Record the 3-minute demo: steps in section 0.10.
1. On a machine where WebRTC is allowed, start the stack (`make up`), open the widget test page, talk to the agent
   for 3 minutes in a LiveKit room, and record the screen; compare with `docs/spikes/demo.mp4`.
2. With provider keys in the secret store: re-run `browser_bench --runs 3`, the voice bench and the model bake-off
   (commands in the spike reports) and fill in the production columns of ADRs 0002 and 0005.
3. Recall.ai key and a test meeting for the live meeting-mode checks (meetings.md "Not measured").
