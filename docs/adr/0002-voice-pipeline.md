# 0002: Voice pipeline (task 0.6)

- Status: accepted for local mode (autonomous build; awaiting human review). The production provider choice is
  open until the Phase 0 measurements are re-run with real provider keys (HUMAN-TODO.md).
- Date: 2026-12-15
- Measurements: docs/spikes/voice.md

## Context
04-worker.md section 10 asks for two pipelines behind one interface: A, cascaded (STT -> LLM -> TTS), and B, realtime
speech-to-speech. Task 0.6 asks for 2 STT and 2 TTS candidates, p50/p90 of end of speech -> first agent audio over 30
English and 30 Hindi turns, a barge-in check, and p50 <= 1.2 s in English for at least one combination.
No vendor keys exist in this build (autonomous-prompt C2/C3), so every candidate is a local model.

## Decisions
1. **Pipeline A, cascaded, is the default** (`VOICE_PIPELINE=cascaded`), built on LiveKit Agents 1.9.3
   `AgentSession`. Pipeline B is selected by the same setting and refused at startup when no realtime key is
   present (`voice/realtime.py`, `RealtimeUnavailableError`). There is no local speech-to-speech model good enough
   for a sales demo, so B is SKIPPED-NEEDS-HUMAN; its adapter is written when a key exists.
2. **Local candidates** (all CPU, chosen by env var, each behind the `SttEngine` / `TtsEngine` protocol with a fake):
   - STT: faster-whisper `small` (and `base`) int8, greedy decoding, language auto-detect; Vosk small en-us / hi
     (one model per language).
   - TTS: Piper (`en_US-lessac-medium`, `hi_IN-pratham-medium`); Kokoro v1.0 int8 (`af_heart`, `hf_alpha`).
   - Model files are downloaded by `python -m demo_agent.voice.models` with pinned SHA-256 checksums; a mismatch
     deletes the file. Archives are unpacked only after checking every entry stays inside the target folder.
3. **The LLM stays behind our `LlmProvider`.** `voice/llm_bridge.py` adapts it to LiveKit's `llm.LLM` using a new
   `LlmProvider.stream_text()` (Ollama NDJSON, OpenAI-compatible SSE, fake). `<think>` blocks are stripped while
   streaming, including tags split across chunks. No vendor SDK is called outside the adapters.
4. **Local STT is non-streaming.** It transcribes each VAD-segmented utterance once. End of turn uses the LiveKit
   multilingual turn-detector model (supports Hindi) plus endpointing delays from section 10
   (`VOICE_TURN_DETECTOR=vad` falls back to silence only).
5. **Barge-in with a non-streaming STT:** section 10 gates interruptions on both 0.5 s of speech and at least 1 word
   (2 in meetings). With no interim transcripts the word count is 0 until the buyer stops, which would make
   barge-in impossible mid-sentence, so the word gate is used only with streaming STTs and the 0.5 s speech gate
   remains (`turn_handling(..., stt_streaming=False)`).
   Conflict recorded in BLOCKERS.md: the task asks for "audio stops within 300 ms of buyer speech" while section 10
   requires 0.5 s of buyer speech before an interruption counts. We follow section 10 and report both "speech start
   -> agent silent" and "interruption detected -> agent silent".
6. **Fillers are emitted from `llm_node`, not `tts_node`.** LiveKit starts the TTS only when the first LLM token
   arrives, so a filler decided in the TTS step could never cover a slow first token. When no token arrives within
   `filler_after_s` (0.9 s) of end of speech, the agent emits one pre-generated filler as its own segment
   (`FlushSentinel`) and `tts_node` plays the cached clip instead of synthesizing it. At most one filler per turn,
   never the same one twice in a row (`voice/fillers.py`).
7. **Language switching** (`voice/language.py`): the reply language changes after 2 consecutive utterances
   detected in another supported language, or 1 utterance of at least 6 words. The instructions are then updated
   and Vosk/Piper/Kokoro switch to that language's model or voice. Only supported languages (`VOICE_LANGUAGES`) count.
8. **Measurement harness in-process.** This laptop's firewall (Public network profile) blocks inbound UDP, so a
   WebRTC test bot cannot reach a local LiveKit server, and the firewall is not ours to change. `voice/loopback.py`
   gives the session a paced 20 ms microphone and a paced speaker, and `spikes/voice_bench.py` plays the same WAV
   prompts a room bot would. WebRTC transport (typically tens of ms on a LAN) is therefore not in the numbers.
   The in-room path (`spikes/voice_agent.py`, `apps/widget/dev/voice-test.html`,
   `spikes/voice_test_server.py`, `infra/livekit/run-local.sh`) is built, but only the page and token server were
   run here; the in-room run is SKIPPED-NEEDS-HUMAN.
9. **Echo-protection warm-up off in the bench only.** LiveKit ignores barge-in for the first ~3 s of agent speech
   (`aec_warmup_duration`) to avoid the agent interrupting itself through the buyer's speakers. In-process there
   is no echo, so the bench and tests turn it off; real sessions keep it.

## Consequences
- Local mode is a functional stand-in, not a latency proof: on an 8-thread CPU without GPU, the LLM (Ollama
  qwen3:4b-instruct) dominates time to first audio. The p50 <= 1.2 s criterion is judged in docs/spikes/voice.md.
- Adding a vendor STT/TTS means one adapter implementing `SttEngine`/`TtsEngine` (or a LiveKit plugin wrapped the
  same way) plus its fake. A streaming STT re-enables the word gate for barge-in automatically.
