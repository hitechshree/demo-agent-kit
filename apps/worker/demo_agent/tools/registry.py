"""Tool registry: tool definitions come only from packages/contracts/schemas/tools (hard rule 1)."""

from __future__ import annotations

import json
import os
from functools import lru_cache
from pathlib import Path

from demo_agent.providers.llm import ToolSpec

BROWSER_TOOLS = (
    "navigate",
    "click",
    "type_text",
    "select_option",
    "scroll",
    "hover",
    "highlight",
    "wait",
    "observe",
)


def contracts_dir() -> Path:
    """`CONTRACTS_DIR` env var, else the repo's packages/contracts found by walking up from this file."""
    override = os.environ.get("CONTRACTS_DIR")
    if override:
        return Path(override)
    for parent in Path(__file__).resolve().parents:
        candidate = parent / "packages" / "contracts"
        if candidate.is_dir():
            return candidate
    raise FileNotFoundError("packages/contracts not found; set CONTRACTS_DIR")


@lru_cache(maxsize=1)
def _all_tools() -> dict[str, tuple[ToolSpec, tuple[str, ...]]]:
    out: dict[str, tuple[ToolSpec, tuple[str, ...]]] = {}
    for path in sorted((contracts_dir() / "schemas" / "tools").glob("*.json")):
        if path.name.startswith("_"):
            continue
        raw = json.loads(path.read_text(encoding="utf-8"))
        spec = ToolSpec(name=raw["name"], description=raw["description"], parameters=raw["parameters"])
        out[spec.name] = (spec, tuple(raw["channels"]))
    return out


def for_channel(channel: str, only: tuple[str, ...] | None = None) -> tuple[ToolSpec, ...]:
    """Tools offered to the model in a channel, optionally limited to `only` (e.g. BROWSER_TOOLS)."""
    return tuple(
        spec
        for name, (spec, channels) in _all_tools().items()
        if channel in channels and (only is None or name in only)
    )


def all_tools() -> dict[str, tuple[ToolSpec, tuple[str, ...]]]:
    """Every contract tool by name: (spec, channels)."""
    return _all_tools()
