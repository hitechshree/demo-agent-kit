"""Messages to the stage page on the LiveKit `stage` data topic (06-frontend.md section 2; ADR 0025).

agent -> stage: `{type: "persona", name}`, `{type: "presence", state}`, `{type: "slide", deck_id, slide_index,
url}` (`slide_index` -1 returns to the product; `url` must be same-origin, the stage page enforces it too).

Task 2.4's slide presenter publishes raw `(topic, bytes)` (`tools.present_slides.StagePublisher`, satisfied by
`LiveKitRunner.publish`); `TopicStagePublisher` adapts that same publisher to this module's typed
`publish(message)`, so meeting mode and slides share one data path (ADR 0038, merge notes).
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable
from typing import Literal, Protocol

from pydantic import BaseModel, ConfigDict, Field

STAGE_TOPIC = "stage"


class _StageMessage(BaseModel):
    model_config = ConfigDict(frozen=True)


class PersonaMessage(_StageMessage):
    type: Literal["persona"] = "persona"
    name: str = Field(min_length=1, max_length=100)


class PresenceMessage(_StageMessage):
    type: Literal["presence"] = "presence"
    state: Literal["active", "paused"]


class SlideMessage(_StageMessage):
    type: Literal["slide"] = "slide"
    deck_id: str = Field(max_length=64)
    slide_index: int = Field(ge=-1)
    url: str = ""


StageMessage = PersonaMessage | PresenceMessage | SlideMessage


class StagePublisher(Protocol):
    async def publish(self, message: StageMessage) -> None: ...


class DataChannelStagePublisher:
    """Publishes on the `stage` topic through a sender (the LiveKit room's `publish_data`)."""

    def __init__(self, send: Callable[[bytes, str], Awaitable[None]]) -> None:
        self._send = send

    async def publish(self, message: StageMessage) -> None:
        await self._send(message.model_dump_json().encode("utf-8"), STAGE_TOPIC)


class TopicPublisher(Protocol):
    """`(topic, bytes)` publisher: `LiveKitRunner.publish`, task 2.4's `StagePublisher`."""

    async def publish(self, topic: str, payload: bytes) -> None: ...


class TopicStagePublisher:
    """Adapter: this module's `StagePublisher` over a `(topic, bytes)` publisher."""

    def __init__(self, inner: TopicPublisher) -> None:
        self._inner = inner

    async def publish(self, message: StageMessage) -> None:
        await self._inner.publish(STAGE_TOPIC, message.model_dump_json().encode("utf-8"))


class MemoryStagePublisher:
    """Fake for tests and offline replays."""

    def __init__(self) -> None:
        self.messages: list[StageMessage] = []

    async def publish(self, message: StageMessage) -> None:
        self.messages.append(message)
