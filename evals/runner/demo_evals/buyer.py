"""Simulated buyer: turns a scenario's buyer turns into utterances.

`say` turns are used verbatim. `generate` turns are written by a buyer model in live mode (seeded per scenario
for reproducibility where the provider honours it) and by the scenario's `fake_reply` in fake mode.
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable, Sequence

from demo_evals.scenarios import Buyer, BuyerTurn

# (system prompt, user prompt, seed) -> buyer utterance
TextModel = Callable[[str, str, int], Awaitable[str]]

BUYER_SYSTEM = (
    "You play a B2B software buyer in a product demo. Profile: {profile}. "
    "Write only your next spoken line to the demo agent: one or two short sentences, no quotes, no stage "
    "directions. Follow the instruction for this line."
)
MAX_UTTERANCE_CHARS = 400


def _transcript(history: Sequence[tuple[str, str]]) -> str:
    return "\n".join(f"{who}: {text}" for who, text in history[-12:]) or "(the demo has just started)"


class SimulatedBuyer:
    def __init__(self, buyer: Buyer, model: TextModel | None = None) -> None:
        self._buyer = buyer
        self._model = model

    async def utterance(self, turn: BuyerTurn, index: int, history: Sequence[tuple[str, str]]) -> str:
        if turn.say is not None:
            return turn.say
        if self._model is None:
            return turn.fake_reply or ""
        prompt = (
            f"Conversation so far:\n{_transcript(history)}\n\nInstruction for your next line: {turn.generate}"
        )
        text = await self._model(
            BUYER_SYSTEM.format(profile=self._buyer.profile), prompt, self._buyer.seed + index
        )
        text = text.strip().strip('"').strip()
        return text[:MAX_UTTERANCE_CHARS] or (turn.fake_reply or "")
