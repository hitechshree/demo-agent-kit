"""`type_text` tool (01-contracts.md 1.1), run by the action executor with every guardrail."""

from __future__ import annotations

from demo_agent.tools.base import BrowserTool

TOOL = BrowserTool("type_text")
