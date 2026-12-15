from __future__ import annotations

import asyncio
from typing import Any

from livekit.agents import llm

from demo_agent.agent.loop import OnSpeech, TurnResult
from demo_agent.voice.agent_bridge import APOLOGY_LINE, AgentLoopLLM, last_user_text


def ctx(*messages: tuple[str, str]) -> llm.ChatContext:
    c = llm.ChatContext.empty()
    for role, text in messages:
        c.add_message(role=role, content=text)  # type: ignore[arg-type]
    return c


def result() -> TurnResult:
    return TurnResult(
        speech=(), steps=(), llm_calls=1, input_tokens=0, output_tokens=0, wall_ms=0, escalated=False,
        hit_step_limit=False,
    )  # fmt: skip


class StubLoop:
    """Speaks the scripted lines with an optional pause between them; records overlap."""

    def __init__(self, lines: list[str], pause: float = 0.0, fail: bool = False) -> None:
        self.lines = lines
        self.pause = pause
        self.fail = fail
        self.utterances: list[str] = []
        self.running = 0
        self.max_running = 0
        self.finished = 0

    async def handle_turn(self, utterance: str, on_speech: OnSpeech | None = None) -> TurnResult:
        self.utterances.append(utterance)
        self.running += 1
        self.max_running = max(self.max_running, self.running)
        try:
            if self.fail:
                raise RuntimeError("model down")
            for line in self.lines:
                assert on_speech is not None
                await on_speech(line)
                await asyncio.sleep(self.pause)
            self.finished += 1
            return result()
        finally:
            self.running -= 1


async def collect(stream: llm.LLMStream) -> list[str]:
    out: list[str] = []
    async with stream:
        async for chunk in stream:
            if chunk.delta and chunk.delta.content:
                out.append(chunk.delta.content)
    return out


def test_last_user_text() -> None:
    assert last_user_text(ctx(("user", "first"), ("assistant", "ok"), ("user", " second "))) == "second"
    assert last_user_text(ctx(("system", "x"))) == ""


async def test_streams_each_spoken_line_and_reports_the_turn() -> None:
    loop = StubLoop(["Opening invoices.", "Here they are."])
    seen: list[str] = []
    bridge = AgentLoopLLM(loop, "agent", on_turn=lambda u, _r: seen.append(u))  # type: ignore[arg-type]
    chunks = await collect(bridge.chat(chat_ctx=ctx(("user", "show invoices"))))
    assert chunks == ["Opening invoices. ", "Here they are. "]
    assert loop.utterances == ["show invoices"] and seen == ["show invoices"]
    assert bridge.model == "agent" and bridge.provider == "agent-loop"
    await bridge.aclose()


async def test_failing_turn_report_does_not_apologise() -> None:
    def broken(_u: str, _r: TurnResult) -> None:
        raise ValueError("metrics sink down")

    bridge = AgentLoopLLM(StubLoop(["Done."]), "agent", on_turn=broken)  # type: ignore[arg-type]
    assert await collect(bridge.chat(chat_ctx=ctx(("user", "hi")))) == ["Done. "]
    await bridge.idle()


async def test_no_user_text_runs_no_turn() -> None:
    loop = StubLoop(["x"])
    bridge = AgentLoopLLM(loop, "agent")  # type: ignore[arg-type]
    assert await collect(bridge.chat(chat_ctx=ctx(("system", "sys")))) == []
    assert loop.utterances == []


async def test_failed_turn_apologises() -> None:
    bridge = AgentLoopLLM(StubLoop([], fail=True), "agent")  # type: ignore[arg-type]
    assert await collect(bridge.chat(chat_ctx=ctx(("user", "hi")))) == [APOLOGY_LINE + " "]


async def test_barge_in_stops_speech_but_not_the_action_and_turns_never_overlap() -> None:
    loop = StubLoop(["one", "two", "three"], pause=0.05)
    bridge = AgentLoopLLM(loop, "agent")  # type: ignore[arg-type]
    first = bridge.chat(chat_ctx=ctx(("user", "first")))
    got: list[Any] = []

    async def read_one() -> None:
        async with first:
            async for chunk in first:
                got.append(chunk)
                break  # the buyer interrupts after the first line

    await read_one()
    second = await collect(bridge.chat(chat_ctx=ctx(("user", "second"))))
    await bridge.idle()
    assert len(got) == 1
    assert loop.finished == 2 and loop.max_running == 1  # first turn finished; second waited for it
    assert second == ["one ", "two ", "three "]


async def test_cancel_stops_a_running_turn() -> None:
    started = asyncio.Event()

    class Slow:
        async def handle_turn(self, utterance: str, on_speech: Any = None) -> Any:
            started.set()
            await asyncio.sleep(30)

    bridge = AgentLoopLLM(Slow(), "m")  # type: ignore[arg-type]
    lines: asyncio.Queue[str | None] = asyncio.Queue()
    bridge.start_turn("hi", lines)
    await started.wait()
    await asyncio.wait_for(bridge.cancel(), 1)
    assert not bridge._turns and lines.get_nowait() is None  # the stream still gets its end marker
