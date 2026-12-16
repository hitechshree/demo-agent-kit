# 0036: Sarvam AI providers in the worker (LLM, STT, TTS, embeddings) and a generic OpenAI-compatible LLM

Status: accepted (autonomous build; awaiting human review). **Stack change: needs the user's approval
(CLAUDE.md section 4)**; the user asked for Sarvam support.
Date: 2026-12-16

## Context
The user asked for Sarvam AI (Indian-language LLM, speech and embeddings) in the worker, and for free-tier
OpenAI-compatible endpoints (Groq, OpenRouter, Gemini's OpenAI endpoint) to be usable for the LLM. No Sarvam
key exists on this machine, so nothing was called live. The public API reference pages could not be read
while the adapters were built (the fetch tool was rate-limited); only the summary notes taken earlier the same
day were available (endpoints, models, auth header, prices, HTTP 402 on exhausted credits). After merging main,
the control-plane Sarvam work (ADR 0037, written from the docs) settled the embeddings endpoint, dimension and task
prefixes and Sarvam-105B's default reasoning; the worker was aligned with it (decisions 1, 7 and 8).

## Stack table change (CLAUDE.md section 4, "LLM access")
The adapter list grows from "OpenAI, Google, Anthropic, Azure OpenAI" to also include **Sarvam AI** and
**any OpenAI-compatible endpoint** (`compat/<model>`). Both reuse the existing `OpenAICompatProvider` (plain
httpx, no vendor SDK). Speech (Saaras STT, Bulbul TTS) and embeddings are new provider adapters behind the
existing interfaces. The CLAUDE.md table itself is not edited here: the user approves and updates it.

## Decisions
1. **LLM.** `OpenAICompatProvider` takes any base URL and optional custom headers. Prefixes:
   `sarvam/<model>` -> `SARVAM_BASE_URL/v2/chat/completions` (default `https://api.sarvam.ai`, shared with the
   control plane), header `api-subscription-key` (`SARVAM_API_KEY`), with `reasoning_effort: null` in every
   request: Sarvam-105B reasons by default, and reasoning tokens are billed, count against the 400-token
   `max_tokens` cap and delay the first spoken word (ADR 0037); `compat/<model>` -> `LLM_OPENAI_BASE_URL` with bearer `LLM_OPENAI_API_KEY` (optional).
   Model names may contain `/` (OpenRouter); only the first `/` splits the prefix. The prefix is `compat`, not
   `openai_compat`, because `openai-compat/` already means Ollama's local `/v1` endpoint. Tool calling and
   SSE streaming go through the unchanged `LlmProvider`/`stream` interface. Adapters are registered only
   when configured (keyless by default).
2. **Errors.** `LlmError` gains `retryable` and `status`. HTTP 402 -> `LlmQuotaError` (not retryable, message
   says credits are exhausted and the account must be topped up); 429, 408, 409, 425 and 5xx -> retryable;
   other 4xx (bad key, bad request) -> not retryable; transport errors -> retryable. Messages carry the status
   only, never the body (it can echo the prompt) or the key. `SarvamError`/`SarvamQuotaError` do the same for
   speech. The existing fallback chain (`session/recovery.py`) still tries the fallback model on any
   `LlmError`; using `retryable` there and in `voice/llm_bridge.py` is left to the owners of those files.
3. **Bake-off.** `model_bakeoff._main` passes keys and the compat base URL from `WorkerSettings`
   (`provider_credentials`) to `build_provider`, so `sarvam/...`, `openai/...` and `compat/...` ids route.
4. **Prices.** `prices.yaml` stays in USD. `sarvam/sarvam-105b`: Rs 10 / Rs 25 per 1M input/output tokens
   (introductory until end-2026, excl. GST) converted at an **assumed 1 USD = 85 INR** (0.1176 / 0.2941).
   `sarvam-105b-conversations` has no published price on the pages read, so it is left out (reported as
   unknown, not free). After the merge the price file has `stt`/`tts` sections: `stt.sarvam` 0.0058 USD/min
   (Rs 0.49) and `tts.sarvam` 23.53 USD per million characters (Rs 2 per 1,000), same assumed rate.
5. **STT (`STT_PROVIDER=sarvam`, `voice/stt/sarvam.py`).** Saaras v4 (`saaras:v4`) behind the synchronous
   `SttEngine` interface. Default `SARVAM_STT_MODE=rest` (one request per VAD segment, 30 s pieces), because
   its shape is the better known one; `realtime` adds `open_stream` so `LocalSTT` streams over the WebSocket
   (`websockets` 17.4 sync client, now a direct dependency; it was already in the lock file). Language is
   auto-detected (`language_code=unknown`), so language switching works as with Whisper.
6. **TTS (`TTS_PROVIDER=sarvam`, `voice/tts/sarvam.py`).** Bulbul v4 Flash (`bulbul:v4-flash`) over the HTTP
   streaming endpoint, 24 kHz PCM16. `iter_pcm` yields audio as it arrives; `synthesize` joins it for the
   sentence-at-a-time `LocalTTS`. Languages: the 11 Bulbul languages (bn, en, gu, hi, kn, ml, mr, or/od,
   pa, ta, te). **Fallback:** any other language goes to local Piper (loaded lazily, resampled to 24 kHz).
   Today's `VOICE_LANGUAGES` (en, hi) never need it. Voice: `SARVAM_TTS_SPEAKER` (empty = Sarvam default).
7. **Embeddings (`EMBEDDING_MODEL=sarvam/embeddinggemma-2`, `EMBEDDING_DIM=768`).** `SarvamEmbeddings`
   (batches of 16) calls `SARVAM_BASE_URL/v2/embeddings`; each vector is checked against `EMBEDDING_DIM` and
   zero-padded to 1536 (ADR 0017 decision 5). EmbeddingGemma needs task prefixes the API does not add: the
   worker compares buyer utterances with playbook intents (short query vs short query), so both get the query
   prefix `task: search result | query: `; the control plane uses the document prefix for knowledge chunks. New
   `build_embeddings(settings)` factory (`ollama/`, `openai/`, `sarvam/`, `fake/`). **Switching the embedding
   model requires re-ingesting every knowledge source and re-embedding playbook intents**; vectors of
   different models are not comparable. The C# ingestion side is a separate task (control-plane branch).
8. **Live wiring (after merging main).** `session/live_factory.py` keeps task 1.7's wiring; its LLM is now
   `build_provider_from_settings` (ollama, openai, sarvam, compat), and `embedder` returns `SarvamEmbeddings`
   for `sarvam/` when the key is set (else None, as for openai without a key). The earlier
   `SARVAM_EMBEDDINGS_URL` setting was dropped in favour of the shared `SARVAM_BASE_URL`.
9. **Factories.** `voice/pipeline.py` only gains `"sarvam"` in the provider tuples, one branch each, and
   Sarvam in the auto-detect list of `stt_language`; construction lives in `voice/sarvam_factory.py` (task
   1.7 edits `voice/*` in parallel).

## Assumptions (unverified API shapes: check against docs.sarvam.ai before production use)
The tests use synthetic responses that encode these same guesses, so passing tests do not prove them.
- STT REST: multipart `file` (WAV) + `model`, `language_code`; response `transcript`, `language_code`.
- STT WebSocket: query `model`, `language-code`, `sample_rate`; client messages
  `{"audio": {"data": <base64 PCM16>, "encoding": "audio/wav", "sample_rate": 16000}}` and `{"type":"flush"}`;
  server `{"type": "data", "data": {"transcript", "language_code"}}`, `{"type": "error"}`.
- TTS stream: JSON `text`, `target_language_code`, `model`, `speech_sample_rate`,
  `output_audio_codec: "linear16"`, `speaker`; response body raw PCM16 (a WAV header is stripped if present).
- Embeddings: no longer an assumption (endpoint, 768 dimensions and prefixes taken from ADR 0037's reading of
  the docs); the live test still prints the dimension.
- `stream_options.include_usage` is accepted by Sarvam's chat endpoint.
- 1 USD = 85 INR.

## Data privacy caveat
Sarvam's data retention and training-use policy was not stated on the pages read. Buyer audio, transcripts,
prompts (with screen observations) and knowledge text would be sent to Sarvam. Until a human has checked the
policy (and a DPA if needed), use Sarvam only with test data, not real customer sessions.

## Consequences
- Live tests: `tests/live/test_sarvam_live.py` (`LIVE_TESTS=1` + `SARVAM_API_KEY`) cover chat, tool calls,
  streaming, TTS->STT round trip, realtime STT and the embedding dimension.
- Open questions: verify the assumptions above; Sarvam-specific voice latency is unmeasured; production
  choice of `sarvam-105b` vs `-conversations` needs the 0.9 bake-off with a key.
