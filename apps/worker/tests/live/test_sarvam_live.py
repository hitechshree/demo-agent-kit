"""Live Sarvam checks (ADR 0036). Run only with LIVE_TESTS=1 and SARVAM_API_KEY (hard rule 11): they spend
credits. `make test-live` or `uv run pytest -m live tests/live -q` from apps/worker. They also verify the
request/response shapes ADR 0036 marks as assumptions."""

from __future__ import annotations

import os

import numpy as np
import pytest

from demo_agent.providers.embeddings import STORED_DIMENSIONS, SarvamEmbeddings
from demo_agent.providers.llm import ChatMessage, LlmResponse, TextDelta, ToolSpec, sarvam_provider
from demo_agent.voice.stt.sarvam import SarvamRealtimeSttEngine, SarvamSttEngine
from demo_agent.voice.tts.sarvam import SarvamTtsEngine

KEY = os.environ.get("SARVAM_API_KEY", "")
pytestmark = [
    pytest.mark.live,
    pytest.mark.skipif(
        os.environ.get("LIVE_TESTS") != "1" or not KEY, reason="needs LIVE_TESTS=1 and SARVAM_API_KEY"
    ),
]
MODEL = os.environ.get("SARVAM_LIVE_MODEL", "sarvam/sarvam-105b")
TOOL = ToolSpec(
    "navigate",
    "Open a page of the app",
    {"type": "object", "properties": {"page_key": {"type": "string"}}, "required": ["page_key"]},
)


async def test_chat_complete_and_tool_call() -> None:
    llm = sarvam_provider(KEY)
    plain = await llm.complete(MODEL, [ChatMessage(role="user", content="Reply with the single word OK.")])
    assert "ok" in plain.text.lower()
    called = await llm.complete(
        MODEL,
        [ChatMessage(role="user", content="Open the page 'reports.sales' using the navigate tool.")],
        [TOOL],
    )
    assert called.tool_calls and called.tool_calls[0].name == "navigate"


async def test_chat_stream_with_tools() -> None:
    events = [
        e
        async for e in sarvam_provider(KEY).stream(
            MODEL, [ChatMessage(role="user", content="Say hello in Hindi, one short sentence.")], [TOOL]
        )
    ]
    assert isinstance(events[-1], LlmResponse) and any(isinstance(e, TextDelta) for e in events)


def test_tts_then_stt_round_trip() -> None:
    speech = SarvamTtsEngine(KEY, sample_rate=16000).synthesize("Hello, this is a short test.", "en")
    assert len(speech.pcm16) > 16000  # more than half a second of audio
    text = SarvamSttEngine(KEY).transcribe(speech.pcm16, None).text.lower()
    assert "test" in text


def test_realtime_stt_stream() -> None:
    speech = SarvamTtsEngine(KEY, sample_rate=16000).synthesize("Show me the sales report.", "en")
    stream = SarvamRealtimeSttEngine(KEY).open_stream("en")
    try:
        for i in range(0, len(speech.pcm16), 3200):
            stream.accept(speech.pcm16[i : i + 3200])
        stream.accept(np.zeros(16000, dtype=np.int16).tobytes())  # 1 s of silence ends the segment
        assert "sales" in stream.finish().text.lower()
    finally:
        stream.close()


async def test_embeddings_dimensions() -> None:
    raw = await SarvamEmbeddings(KEY, pad_to=None).embed(["pricing plans", "योजनाएँ"])
    assert len(raw) == 2 and 0 < len(raw[0]) <= STORED_DIMENSIONS
    print(f"embeddinggemma-2 dimensions: {len(raw[0])}")  # set EMBEDDING_DIM to this
