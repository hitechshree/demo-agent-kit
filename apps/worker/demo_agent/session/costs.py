"""Cost accounting (04-worker.md section 13): prices from PRICES_FILE (config/prices.yaml)."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

import yaml

DEFAULT_PRICES_FILE = Path(__file__).resolve().parents[2] / "config" / "prices.yaml"
PER_MILLION = 1_000_000


@dataclass(frozen=True)
class TokenPrice:
    input_per_mtok: float
    output_per_mtok: float


@dataclass(frozen=True)
class PriceTable:
    version: int
    llm: dict[str, TokenPrice]

    def llm_cost(self, model: str, input_tokens: int, output_tokens: int) -> float | None:
        """USD for one model's tokens, or None if the model has no price (unknown, not free)."""
        price = self.llm.get(model)
        if price is None:
            return None
        return (input_tokens * price.input_per_mtok + output_tokens * price.output_per_mtok) / PER_MILLION


def load_prices(path: Path = DEFAULT_PRICES_FILE) -> PriceTable:
    data = yaml.safe_load(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict) or not isinstance(data.get("llm"), dict):
        raise ValueError(f"{path.name}: expected a mapping with an 'llm' section")
    llm: dict[str, TokenPrice] = {}
    for model, entry in data["llm"].items():
        if not isinstance(entry, dict):
            raise ValueError(f"{path.name}: price for {model} must be a mapping")
        try:
            inp, out = float(entry["input_per_mtok"]), float(entry["output_per_mtok"])
        except (KeyError, TypeError, ValueError) as exc:
            raise ValueError(f"{path.name}: bad price for {model}") from exc
        if inp < 0 or out < 0:
            raise ValueError(f"{path.name}: negative price for {model}")
        llm[str(model)] = TokenPrice(inp, out)
    return PriceTable(version=int(data.get("version", 1)), llm=llm)
