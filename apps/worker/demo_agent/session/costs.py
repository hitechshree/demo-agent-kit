"""Cost accounting (04-worker.md section 13): per-model prices from config/prices.yaml (`PRICES_FILE`)."""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from pathlib import Path

import yaml

from demo_agent.contracts.models import SessionUsage


def _price(value: object) -> float | None:
    """A finite, non-negative number (bools and strings rejected), else None."""
    if isinstance(value, bool) or not isinstance(value, int | float):
        return None
    number = float(value)
    return number if math.isfinite(number) and number >= 0 else None


DEFAULT_PRICES_FILE = Path(__file__).resolve().parents[2] / "config" / "prices.yaml"
PER_MILLION = 1_000_000


@dataclass(frozen=True)
class TokenPrice:
    input_per_mtok: float
    output_per_mtok: float


COMPONENTS = ("llm", "stt", "tts", "meeting")


@dataclass(frozen=True)
class PriceTable:
    """`stt` is USD per audio minute and `tts` USD per million characters, keyed by provider id
    (`STT_PROVIDER` / `TTS_PROVIDER`); `meeting_per_minute` is the meeting-bot price (None = unknown)."""

    version: int
    llm: dict[str, TokenPrice]
    stt: dict[str, float] = field(default_factory=dict)
    tts: dict[str, float] = field(default_factory=dict)
    meeting_per_minute: float | None = None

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
        inp, out = _price(entry.get("input_per_mtok")), _price(entry.get("output_per_mtok"))
        if inp is None or out is None:
            raise ValueError(f"{path.name}: price for {model} must be a finite number >= 0")
        llm[str(model)] = TokenPrice(inp, out)
    return PriceTable(
        version=int(data.get("version", 1)),
        llm=llm,
        stt=_unit_prices(data, "stt", "per_minute", path),
        tts=_unit_prices(data, "tts", "per_mchar", path),
        meeting_per_minute=_meeting_price(data, path),
    )


def _unit_prices(data: dict[str, object], section: str, key: str, path: Path) -> dict[str, float]:
    """Optional `<section>: {provider: {<key>: price}}`; a present but malformed entry is an error."""
    entries = data.get(section)
    if entries is None:
        return {}
    if not isinstance(entries, dict):
        raise ValueError(f"{path.name}: '{section}' must be a mapping")
    prices: dict[str, float] = {}
    for provider, entry in entries.items():
        value = _price(entry.get(key)) if isinstance(entry, dict) else None
        if value is None:
            raise ValueError(f"{path.name}: {section} price for {provider} needs {key} >= 0")
        prices[str(provider)] = value
    return prices


def _meeting_price(data: dict[str, object], path: Path) -> float | None:
    entry = data.get("meeting")
    if entry is None:
        return None
    value = _price(entry.get("per_minute")) if isinstance(entry, dict) else None
    if value is None:
        raise ValueError(f"{path.name}: meeting needs per_minute >= 0")
    return value


@dataclass(frozen=True)
class CostBreakdown:
    """USD per component (`COMPONENTS`) and whether every metered unit had a price."""

    components: dict[str, float]
    complete: bool

    @property
    def total(self) -> float:
        return round(sum(self.components.values()), 6)


@dataclass
class UsageMeter:
    """Per-session usage (section 13). Mutable by design: one meter per session, updated from the hot path."""

    llm_tokens: dict[str, list[int]] = field(default_factory=dict)
    stt_by_provider: dict[str, float] = field(default_factory=dict)
    tts_by_provider: dict[str, int] = field(default_factory=dict)
    speaking_s: float = 0.0
    stt_seconds: float = 0.0
    tts_chars: int = 0
    screenshots: int = 0
    meeting_minutes: float = 0.0

    def llm(self, model: str, input_tokens: int, output_tokens: int) -> None:
        totals = self.llm_tokens.setdefault(model, [0, 0])
        totals[0] += max(0, input_tokens)
        totals[1] += max(0, output_tokens)

    def stt(self, provider: str, seconds: float) -> None:
        """Audio seconds sent to one STT provider (also counted in `stt_seconds`)."""
        seconds = max(0.0, seconds)
        self.stt_by_provider[provider] = self.stt_by_provider.get(provider, 0.0) + seconds
        self.stt_seconds += seconds

    def tts(self, provider: str, chars: int) -> None:
        """Characters synthesised by one TTS provider (also counted in `tts_chars`)."""
        chars = max(0, chars)
        self.tts_by_provider[provider] = self.tts_by_provider.get(provider, 0) + chars
        self.tts_chars += chars

    def usage(self, duration_s: float) -> SessionUsage:
        return SessionUsage(
            duration_s=max(0.0, round(duration_s, 3)),
            speaking_s=round(self.speaking_s, 3),
            llm_input_tokens=sum(t[0] for t in self.llm_tokens.values()),
            llm_output_tokens=sum(t[1] for t in self.llm_tokens.values()),
            stt_seconds=round(self.stt_seconds, 3),
            tts_chars=self.tts_chars,
            screenshots=self.screenshots,
            meeting_minutes=round(self.meeting_minutes, 3),
        )

    def cost_usd(self, prices: PriceTable | None) -> tuple[float, bool]:
        """(USD, complete). Units without a price add nothing and make the figure incomplete (logged by the
        caller)."""
        breakdown = self.breakdown(prices)
        return breakdown.total, breakdown.complete

    def breakdown(self, prices: PriceTable | None) -> CostBreakdown:
        """Cost per component. STT/TTS seconds or characters not attributed to a provider, and meeting minutes
        without a meeting price, are unpriced: they make the breakdown incomplete."""
        costs = dict.fromkeys(COMPONENTS, 0.0)
        if prices is None:
            return CostBreakdown(costs, not self._metered())
        complete = True
        for model, (inp, out) in self.llm_tokens.items():
            cost = prices.llm_cost(model, inp, out)
            if cost is None:
                complete = False
            else:
                costs["llm"] += cost
        for provider, seconds in self.stt_by_provider.items():
            if provider in prices.stt:
                costs["stt"] += seconds / 60 * prices.stt[provider]
            else:
                complete = False
        for provider, chars in self.tts_by_provider.items():
            if provider in prices.tts:
                costs["tts"] += chars * prices.tts[provider] / PER_MILLION
            else:
                complete = False
        if self.meeting_minutes > 0:
            if prices.meeting_per_minute is None:
                complete = False
            else:
                costs["meeting"] += self.meeting_minutes * prices.meeting_per_minute
        unattributed = self.stt_seconds > sum(self.stt_by_provider.values()) + 1e-9 or self.tts_chars > sum(
            self.tts_by_provider.values()
        )
        return CostBreakdown({k: round(v, 6) for k, v in costs.items()}, complete and not unattributed)

    def _metered(self) -> bool:
        return bool(self.llm_tokens) or self.stt_seconds > 0 or self.tts_chars > 0 or self.meeting_minutes > 0

    def token_totals(self) -> dict[str, tuple[int, int]]:
        """(input, output) tokens per model."""
        return {model: (t[0], t[1]) for model, t in self.llm_tokens.items()}
