"""Browser control spike CLI (task 0.5).

    uv run python -m demo_agent.spikes.browser --task "Search for Initech" --model ollama/qwen3:4b

Signs in to the fixture app with the credential from the secret store, runs one text-only agent turn, prints
every tool call and result, and saves a screenshot per step to docs/spikes/browser/<run-id>/.
"""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import json
import sys
import time
import uuid
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any

from playwright.async_api import Error as PlaywrightError

from demo_agent import contracts as c
from demo_agent.agent import prompts
from demo_agent.agent.loop import AgentLoop, TurnResult
from demo_agent.browser.executor import ActionExecutor
from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import login
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.knowledge.map_client import ProductMap, load_map
from demo_agent.providers.llm import ChatMessage, LlmProvider, build_provider
from demo_agent.providers.secrets import FileSecretStore, SecretStore
from demo_agent.tools import registry

FIXTURE_MAP = Path(__file__).parent / "fixture_map.json"
CREDENTIAL_REF = "dev/fixture/login"
REPO_ROOT = Path(__file__).resolve().parents[4]
DEFAULT_OUT = REPO_ROOT / "docs" / "spikes" / "browser"
DEFAULT_VAULT = REPO_ROOT / "run" / "secrets" / "dev-vault.json"
# The spike measures browser control: the greeting turn is already done (docs/spikes/browser.md).
GREETING = (
    ChatMessage(
        role="user", content='Buyer said: "Hi, I am Sam. I run finance operations at a 40-person agency."'
    ),
    ChatMessage(role="assistant", content="Nice to meet you, Sam. What would you like me to show you first?"),
)


@dataclass
class RunRecord:
    run_id: str
    task: str
    model: str
    strong_model: str
    speech: list[str] = field(default_factory=list)
    steps: list[dict[str, Any]] = field(default_factory=list)
    llm_calls: int = 0
    input_tokens: int = 0
    output_tokens: int = 0
    wall_ms: int = 0
    login_ms: int = 0
    escalated: bool = False
    hit_step_limit: bool = False
    visited_urls: list[str] = field(default_factory=list)
    blocked: list[dict[str, Any]] = field(default_factory=list)
    final_url: str = ""
    final_observation: str = ""
    error: str | None = None


@dataclass
class SpikeSession:
    """Everything one spike run owns; one browser context per run (hard rule 6)."""

    product_map: ProductMap
    runtime: BrowserRuntime
    executor: ActionExecutor
    record: RunRecord
    out_dir: Path | None
    echo: bool
    _shot: int = 0

    async def execute(self, tool: str, args: dict[str, Any]) -> c.ToolResult:
        result = await self.executor.execute(tool, args)
        self._shot += 1
        if self.echo:
            code = f" {result.error_code.value}" if result.error_code else ""
            print(f"  -> {tool}({json.dumps(args)}) ok={result.ok}{code} {result.message}", flush=True)
        if self.out_dir is not None:
            with contextlib.suppress(PlaywrightError):
                await self.runtime.page.screenshot(
                    path=str(self.out_dir / f"step-{self._shot:02d}-{tool}.jpg"), type="jpeg", quality=70
                )
        return result

    async def observe_text(self) -> str:
        return (await self.executor.observe()).text


async def run_task(
    task: str,
    model: str,
    llm: LlmProvider,
    base_url: str,
    secrets: SecretStore,
    *,
    strong_model: str | None = None,
    out_root: Path | None = DEFAULT_OUT,
    echo: bool = False,
    headless: bool = True,
    max_steps: int = 8,
) -> RunRecord:
    run_id = time.strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:6]
    record = RunRecord(run_id=run_id, task=task, model=model, strong_model=strong_model or model)
    product_map = load_map(FIXTURE_MAP, base_url)
    out_dir = None
    if out_root is not None:
        out_dir = out_root / run_id
        out_dir.mkdir(parents=True, exist_ok=True)

    def on_event(event_type: str, payload: dict[str, Any]) -> None:
        if event_type == "guardrail.blocked":
            record.blocked.append(payload)

    guard = Guardrails(product_map.forbidden, product_map.url_allowlist, product_map.base_url, "widget")
    runtime = BrowserRuntime(product_map, guard, on_event)
    executor = ActionExecutor(runtime, guard, product_map, on_event, show_typing=False)
    session = SpikeSession(product_map, runtime, executor, record, out_dir, echo)
    try:
        page = await runtime.start(headless=headless)
        page.on(
            "framenavigated", lambda f: record.visited_urls.append(f.url) if f.parent_frame is None else None
        )
        login_started = time.monotonic_ns()
        await login(page, product_map, await secrets.get_login(CREDENTIAL_REF))
        record.login_ms = (time.monotonic_ns() - login_started) // 1_000_000
        loop = AgentLoop(
            llm,
            registry.for_channel("widget", only=registry.BROWSER_TOOLS),
            session.execute,
            session.observe_text,
            prompts.PromptContext(
                product_map=product_map,
                tenant_name="Fixture Co",
                visitor_name="Sam",
                visitor_summary="Sam, finance operations lead at a 40-person agency",
            ),
            fast_model=model,
            strong_model=strong_model or model,
            max_steps=max_steps,
        )
        loop.state.history.extend(GREETING)
        _fill(record, await loop.handle_turn(task))
        record.final_url = runtime.page.url
        record.final_observation = (await executor.observe()).text
    except Exception as exc:  # spike harness: record and continue with the next run
        record.error = f"{type(exc).__name__}: {str(exc)[:200]}"
    finally:
        await runtime.close()
    if out_dir is not None:
        (out_dir / "run.json").write_text(json.dumps(asdict(record), indent=2), encoding="utf-8")
    return record


def _fill(record: RunRecord, turn: TurnResult) -> None:
    record.speech = list(turn.speech)
    record.steps = [
        {
            "tool": s.tool,
            "args": s.args,
            "ok": s.result.ok,
            "error_code": s.result.error_code.value if s.result.error_code else None,
            "message": s.result.message,
            "model": s.model,
        }
        for s in turn.steps
    ]
    record.llm_calls = turn.llm_calls
    record.input_tokens = turn.input_tokens
    record.output_tokens = turn.output_tokens
    record.wall_ms = turn.wall_ms
    record.escalated = turn.escalated
    record.hit_step_limit = turn.hit_step_limit


def parse_args(argv: list[str]) -> argparse.Namespace:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--task", required=True)
    p.add_argument("--model", default="ollama/qwen3:4b")
    p.add_argument("--strong-model", default=None)
    p.add_argument("--base-url", default="http://127.0.0.1:4000")
    p.add_argument("--vault", type=Path, default=DEFAULT_VAULT)
    p.add_argument("--ollama-url", default="http://127.0.0.1:11434")
    p.add_argument("--headed", action="store_true")
    return p.parse_args(argv)


async def _main(argv: list[str]) -> int:
    args = parse_args(argv)
    llm = build_provider(args.ollama_url)
    print(f"task: {args.task}\nmodel: {args.model}", flush=True)
    record = await run_task(
        args.task,
        args.model,
        llm,
        args.base_url,
        FileSecretStore(args.vault),
        strong_model=args.strong_model,
        echo=True,
        headless=not args.headed,
    )
    for line in record.speech:
        print(f"agent: {line}")
    print(
        f"run {record.run_id}: {len(record.steps)} tool calls, {record.llm_calls} LLM calls, "
        f"{record.input_tokens}+{record.output_tokens} tokens, {record.wall_ms} ms, error={record.error}"
    )
    return 0 if record.error is None else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
