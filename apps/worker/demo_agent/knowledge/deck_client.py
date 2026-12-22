"""Slide decks from Core.Api with the worker JWT (ADR 0032).

`GET /internal/v1/worker/decks` lists the ready decks of the session's app (plus tenant-wide decks);
`GET /internal/v1/worker/decks/{id}` returns one with each slide's title, text, speaker notes and a signed,
same-origin `image_url` that the stage page loads. The tenant and app come from the token's session on the
server (hard rule 7). Slide text and notes are untrusted document text (hard rule 5).
`FakeDeckClient` is the offline stand-in for tests (hard rule 11).
"""

from __future__ import annotations

from typing import Protocol
from uuid import UUID

import httpx
from pydantic import BaseModel, ConfigDict, Field, ValidationError

DECKS_PATH = "/internal/v1/worker/decks"
TIMEOUT_S = 3.0
MAX_BODY_BYTES = 2 * 1024 * 1024


class _Model(BaseModel):
    model_config = ConfigDict(frozen=True, extra="ignore")


class Slide(_Model):
    slide_index: int = Field(ge=0)
    title: str | None = None
    text: str = ""
    notes: str = ""
    image_url: str


class Deck(_Model):
    id: UUID
    title: str
    slide_count: int = Field(ge=0)
    slides: tuple[Slide, ...] = ()

    def slide(self, index: int) -> Slide | None:
        return next((s for s in self.slides if s.slide_index == index), None)


class DeckSummary(_Model):
    id: UUID
    title: str
    slide_count: int = Field(ge=0)


class DeckList(_Model):
    decks: tuple[DeckSummary, ...] = ()


class DeckError(RuntimeError):
    """The deck could not be read; the message never contains the token."""


class DeckNotFoundError(DeckError):
    """No ready deck with that id for this session."""


class DeckClient(Protocol):
    async def list_decks(self) -> DeckList: ...

    async def get_deck(self, deck_id: UUID) -> Deck: ...


class HttpDeckClient:
    """Calls Core.Api; one shared `httpx.AsyncClient` per worker process."""

    def __init__(
        self, client: httpx.AsyncClient, core_api_url: str, worker_token: str, timeout_s: float = TIMEOUT_S
    ) -> None:
        self._client = client
        self._base = core_api_url.rstrip("/") + DECKS_PATH
        self._token = worker_token
        self._timeout_s = timeout_s

    async def list_decks(self) -> DeckList:
        raw = await self._get(self._base)
        try:
            return DeckList.model_validate_json(raw)
        except ValidationError:
            raise DeckError("deck list malformed") from None

    async def get_deck(self, deck_id: UUID) -> Deck:
        raw = await self._get(f"{self._base}/{deck_id}")
        try:
            return Deck.model_validate_json(raw)
        except ValidationError:
            raise DeckError("deck response malformed") from None

    async def _get(self, url: str) -> bytes:
        try:
            response = await self._client.get(
                url, headers={"Authorization": f"Bearer {self._token}"}, timeout=self._timeout_s
            )
        except httpx.HTTPError as exc:
            raise DeckError(f"core api unreachable: {type(exc).__name__}") from None
        if response.status_code == 404:
            raise DeckNotFoundError("deck not found")
        if response.status_code != 200:
            raise DeckError(f"core api answered {response.status_code}")
        if len(response.content) > MAX_BODY_BYTES:
            raise DeckError("deck response too large")
        return response.content


class FakeDeckClient:
    """In-memory decks for tests; records requested ids."""

    def __init__(self, decks: tuple[Deck, ...] = (), error: DeckError | None = None) -> None:
        self._decks = {d.id: d for d in decks}
        self._error = error
        self.requested: list[UUID] = []

    async def list_decks(self) -> DeckList:
        if self._error is not None:
            raise self._error
        return DeckList(
            decks=tuple(
                DeckSummary(id=d.id, title=d.title, slide_count=d.slide_count) for d in self._decks.values()
            )
        )

    async def get_deck(self, deck_id: UUID) -> Deck:
        self.requested.append(deck_id)
        if self._error is not None:
            raise self._error
        deck = self._decks.get(deck_id)
        if deck is None:
            raise DeckNotFoundError("deck not found")
        return deck
