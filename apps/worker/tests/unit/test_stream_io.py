from __future__ import annotations

import asyncio
import time

import numpy as np
from livekit import rtc

from demo_agent.voice.loopback import PacedSpeaker, SpeechTimeline
from demo_agent.voice.stream_io import StreamMicrophone

RATE = 16_000
FRAME = RATE // 50  # samples per 20 ms


def tone(samples: int, value: int = 1000) -> bytes:
    return np.full(samples, value, dtype=np.int16).tobytes()


async def test_microphone_plays_buffered_audio_then_silence_at_real_time_pace() -> None:
    mic = StreamMicrophone(RATE)
    data = tone(FRAME * 2)
    mic.feed(data[:3])  # odd byte count: the trailing byte waits for the next feed
    mic.feed(data[3:])
    assert mic.buffered_s == 0.04
    started = time.monotonic()
    frames = [await mic.__anext__() for _ in range(3)]
    assert [bytes(f.data) for f in frames[:2]] == [data[: FRAME * 2], data[FRAME * 2 :]]
    assert not np.frombuffer(bytes(frames[2].data), dtype=np.int16).any()  # silence when empty
    assert time.monotonic() - started >= 0.035  # paced, not bursted
    assert all(f.sample_rate == RATE and f.samples_per_channel == FRAME for f in frames)


async def test_microphone_drops_oldest_audio_past_the_cap() -> None:
    mic = StreamMicrophone(RATE, max_buffer_s=0.02)
    mic.feed(tone(FRAME, 1) + tone(FRAME, 2))
    assert mic.dropped_bytes == FRAME * 2 and mic.buffered_s == 0.02
    frame = await mic.__anext__()
    assert np.frombuffer(bytes(frame.data), dtype=np.int16)[0] == 2


async def test_microphone_resumes_pacing_after_a_stall() -> None:
    mic = StreamMicrophone(RATE)
    await mic.__anext__()
    await asyncio.sleep(0.2)  # the loop fell behind: no burst of catch-up frames afterwards
    started = time.monotonic()
    await mic.__anext__()
    await mic.__anext__()
    assert time.monotonic() - started >= 0.015


async def test_speaker_forwards_played_frames_and_clears() -> None:
    played: list[rtc.AudioFrame] = []
    cleared: list[bool] = []
    speaker = PacedSpeaker(
        RATE, SpeechTimeline(), on_frame=played.append, on_clear=lambda: cleared.append(True)
    )
    await speaker.capture_frame(rtc.AudioFrame(tone(FRAME * 3), RATE, 1, FRAME * 3))
    for _ in range(100):
        if len(played) >= 2:
            break
        await asyncio.sleep(0.01)
    speaker.clear_buffer()
    count = len(played)
    await asyncio.sleep(0.05)
    assert 2 <= count <= 3 and len(played) == count and cleared == [True]
    await speaker.aclose()
