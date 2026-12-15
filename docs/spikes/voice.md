# Spike 0.6: voice pipeline (local-mode numbers)

> **Local-mode numbers.** Every engine here is a local model on a laptop CPU (no GPU, no vendor keys). The
> numbers show how the pipeline behaves, not what production will reach. Re-run with real provider keys
> before choosing providers (HUMAN-TODO.md). Decisions: docs/adr/0002-voice-pipeline.md.

## Setup
- Code: `apps/worker/demo_agent/voice` (pipeline), `demo_agent/spikes/voice_bench.py` (measurement),
  `demo_agent/spikes/voice_agent.py` + `apps/widget/dev/voice-test.html` + `demo_agent/spikes/voice_test_server.py`
  (in-room path).
- Machine: Intel Core i3-1215U (6 cores / 8 threads), 16 GB RAM, no GPU, Windows 11.
- Pipeline A (cascaded) on LiveKit Agents 1.9.3: Silero VAD, LiveKit multilingual end-of-turn model, endpointing
  0.4-2.0 s, interruptions after 0.5 s of speech, preemptive generation on, one filler at 0.9 s.
- LLM: `ollama/qwen3:4b-instruct` (Ollama 0.40.22, CPU), the demo system prompt for the fixture app plus a
  "voice test" note asking for one or two short sentences without tools.
- STT candidates: faster-whisper `small` int8 (language auto-detect), Vosk small (`en-us-0.15`, `hi-0.22`).
- TTS candidates: Piper (`en_US-lessac-medium`, `hi_IN-pratham-medium`), Kokoro v1.0 int8 (`af_heart`, `hf_alpha`).
- Pipeline B (realtime speech-to-speech): not measured, no key (SKIPPED-NEEDS-HUMAN).
- Prompts: 30 English and 30 Hindi buyer questions about the fixture app (`spikes/voice_prompts.py`), plus one long
  question and one interruption line per language, synthesized once with Kokoro (`am_michael`, `hm_omega`) into
  WAV files so every run hears identical audio.

## How it is measured
The task asks for a test bot that plays WAV prompts into a LiveKit room. On this laptop the firewall (Public
network profile, not ours to change) blocks the inbound UDP that WebRTC needs, so the bot could not connect
(ICE failed both on 127.0.0.1 and on the LAN address). The bench therefore runs the same `AgentSession` in-process:
`voice/loopback.py` feeds the WAV into the session's audio input in real-time 20 ms frames and records the
session's audio output in real time. WebRTC transport, typically tens of ms on a LAN, is not included.

- **Latency** = last frame of buyer speech sent -> first non-silent agent frame played. It includes VAD silence
  detection, end-of-turn delay, STT, LLM first sentence, TTS first chunk and the filler (if one played first).
- **Breakdown** comes from LiveKit's per-turn metrics on the chat items (end-of-turn delay, transcription delay,
  LLM time to first token, TTS time to first byte).
- **Barge-in**: during a long answer the bot plays the interruption line. "Stop" = when the session cut agent
  playback (the speaker's `clear_buffer`), measured from the start of the buyer's interrupting speech.
- Each combination: 1 warm-up turn (not counted), 30 turns, 5 barge-in trials, per language.

Run with (from `apps/worker`, Ollama running, models from `python -m demo_agent.voice.models`):
```
uv run --extra local-voice python -m demo_agent.spikes.voice_bench --langs en hi --turns 30 --barge-in 5
uv run --extra local-voice python -m demo_agent.spikes.voice_bench --summarize ../../docs/spikes/voice/results-<stamp>.json
```

## Results (local mode, 2026-12-15, `results-20261215-114628.json`)

Times in ms. "First audio" is what the buyer hears first: the filler ("Sure,") whenever the answer is not ready by
0.9 s, which was every turn. "Answer" is the first audio of the answer itself. Breakdown columns are LiveKit's
per-turn metrics (p50).

| Combination | Lang | Turns ok | First audio p50 | p90 | Answer p50 | p90 | End of turn p50 | STT p50 | LLM TTFT p50 | TTS TTFB p50 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| faster_whisper small + kokoro | en | 30/30 | 6704 | 8037 | 19679 | 23226 | 6572 | 6333 | 5678 | 3084 |
| faster_whisper small + piper | en | 30/30 | 6469 | 6918 | 14742 | 20195 | 6338 | 6091 | 5499 | 541 |
| vosk + kokoro | en | 30/30 | 1445 | 6758 | 14203 | 21842 | 1305 | 613 | 5955 | 985 |
| **vosk + piper** | en | 30/30 | **1132** | 2281 | 10796 | 18050 | 901 | 334 | 4688 | 518 |
| faster_whisper small + kokoro | hi | 30/30 | 10320 | 16263 | 40750 | 47328 | 10195 | 9848 | 9024 | n/a* |
| faster_whisper small + piper | hi | 30/30 | 8531 | 12039 | 27117 | 45414 | 8400 | 8063 | 8430 | 611 |
| vosk + kokoro | hi | 30/30 | 1367 | 2097 | 23657 | 33497 | 1200 | 510 | 8367 | 6292 |
| vosk + piper | hi | 30/30 | 1203 | 1899 | 29406 | 36372 | 1094 | 586 | 9857 | 513 |

\* LiveKit reported no TTS metric for these turns.

### Barge-in
"Stop" = time from the start of the buyer's interrupting speech to the session cutting agent playback.

| Combination | Lang | Trials measured | Stop p50 | p90 | max |
| --- | --- | --- | --- | --- | --- |
| faster_whisper small + kokoro | en | 4/5 | 570 | 578 | 578 |
| faster_whisper small + piper | en | 3/5 | 578 | 591 | 594 |
| vosk + kokoro | en | 4/5 | 703 | 762 | 781 |
| vosk + piper | en | 5/5 | 828 | 875 | 906 |
| faster_whisper small + kokoro | hi | 1/5 | 718 | 718 | 718 |
| faster_whisper small + piper | hi | 3/5 | 578 | 691 | 719 |
| vosk + kokoro | hi | 3/5 | 828 | 854 | 860 |
| vosk + piper | hi | 2/5 | 789 | 845 | 859 |

- In every measured trial the agent stopped; in none did it keep talking over the buyer. The 15 unmeasured trials
  are harness timing, not missed interruptions: the answer had already ended when the interruption played (5), or
  no agent audio arrived within the trial window (10, mostly Hindi, where answers took 25-40 s to start).
- 300 ms is not reachable with the turn-taking rule in 04-worker.md section 10: an interruption counts only after
  0.5 s of buyer speech. Measured stop minus that 0.5 s gate is 70-410 ms. Which target is meant is open
  (BLOCKERS.md B-004).

### What the numbers say
- **STT**: Vosk streams (transcribes while the buyer talks), so its result is ready 0.3-0.6 s after the end of speech.
  faster-whisper `small` only starts after the end of speech and needs 6-10 s on this CPU. Recognition accuracy (WER)
  was not measured.
- **LLM** dominates the answer: qwen3:4b-instruct on CPU generates about 9.5 tokens/s, so the first sentence takes
  4.7-9.9 s (Hindi is slower: more tokens per word).
- **TTS**: Piper's first chunk takes about 0.5 s; Kokoro 1-6 s on CPU.
- **Fillers** cover the gap: with Vosk the buyer hears "Sure," about 1.1-1.4 s after they stop.
- Three turns logged a turn-detector inference timeout under CPU load (vosk + piper en turns 15 and 28, vosk + kokoro
  en turn 14); all three still completed.
- Short screen-streaming test runs (task 0.7) overlapped this run at 17:39:07-17:39:26 and 17:46:59-17:47:35 IST
  (about 1 minute of browser load in a 2.5-hour run); turns in those windows may be slightly slower.

## Recommendation
- **Local mode (dev, tests, keyless):** Vosk + Piper. Fastest first audio (p50 1.1 s English, 1.2 s Hindi), streaming
  STT, light TTS. Keep faster-whisper as the higher-accuracy offline option once a GPU is available.
- **Production:** a streaming cloud STT and TTS with a hosted LLM. Nothing here can rank cloud providers; re-run this
  bench with real keys before choosing (HUMAN-TODO.md).
- Keep the filler: with any LLM slower than ~0.9 s to its first sentence it is what keeps the agent feeling responsive.

## Exit criteria
| Criterion | Result |
| --- | --- |
| At least one combination p50 <= 1.2 s in English | **Met for first audio only**: vosk + piper 1132 ms, but that audio is the filler. The answer itself starts at p50 10.8 s, bound by the CPU LLM. Judging the answer needs real providers: SKIPPED-NEEDS-HUMAN. |
| Hindi numbers recorded | Done (table above). |
| Barge-in within 300 ms | Not met as written (570-906 ms), see B-004; 70-410 ms after the 0.5 s interruption gate. |
| Pipeline B (realtime speech-to-speech) | SKIPPED-NEEDS-HUMAN: no provider key. |
| In-room test (bot plays WAVs into a LiveKit room) | SKIPPED-NEEDS-HUMAN: this laptop's firewall blocks WebRTC (B-003); measured in-process instead. |
