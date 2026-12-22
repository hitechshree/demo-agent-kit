"""CLI: `uv run python -m demo_agent.explore --job job.json --out out/ [--replay] [--no-llm]`.

Also the `MODE=explore` entry of the worker image (`main.py`), with the job file from `EXPLORE_JOB_FILE`.
Exit code 0 on success, 1 on failure. Outputs: `draft_map.json` (import format, ADR 0021), `report.json`
(stats, progress, diff), `progress.jsonl`, `screens/`; replay jobs write `replay.json`.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
from pathlib import Path

import structlog

from demo_agent.config import WorkerSettings
from demo_agent.explore.models import ExploreProgress
from demo_agent.explore.progress import ProgressSink
from demo_agent.explore.run import ExploreJob, run_explore, run_replay
from demo_agent.providers.llm import LlmProvider, build_provider
from demo_agent.providers.secrets import LoginCredential, SecretStore, build_secret_store

log = structlog.get_logger(__name__)


def file_progress_sink(path: Path) -> ProgressSink:
    def sink(progress: ExploreProgress) -> None:
        with path.open("a", encoding="utf-8") as handle:
            handle.write(progress.model_dump_json() + "\n")
        log.info("explore.progress", **progress.model_dump(mode="json"))

    return sink


def secret_store(settings: WorkerSettings) -> SecretStore:
    """The adapter of `SECRET_STORE_KIND`; the plaintext file store only in local, dev and test."""
    return build_secret_store(settings.secret_store_kind, settings.secret_store_path, settings.environment)


async def run_job(
    job_file: Path, out_dir: Path, settings: WorkerSettings, *, replay: bool, use_llm: bool
) -> int:
    job = ExploreJob.model_validate_json(await asyncio.to_thread(job_file.read_text, encoding="utf-8"))
    log.info("explore.job_started", job_id=job.job_id, tenant_id=job.tenant_id, kind=job.kind)
    credential: LoginCredential | None = None
    if job.credential_ref:
        credential = await secret_store(settings).get_login(job.credential_ref)
    await asyncio.to_thread(out_dir.mkdir, parents=True, exist_ok=True)
    if replay or job.kind == "playbook_replay":
        report = await run_replay(job, credential=credential)
        await asyncio.to_thread(
            (out_dir / "replay.json").write_text,
            json.dumps({**report.model_dump(mode="json"), "broken": list(report.broken)}, indent=2),
        )
        log.info("explore.replay_done", job_id=job.job_id, broken=len(report.broken))
        return 0
    llm: LlmProvider | None = (
        build_provider(settings.ollama_base_url, settings.openai_api_key.get_secret_value())
        if use_llm
        else None
    )
    sink = file_progress_sink(out_dir / "progress.jsonl")
    outcome = await run_explore(
        job,
        out_dir,
        credential=credential,
        llm=llm,
        fast_model=settings.llm_fast_model,
        strong_model=settings.llm_strong_model,
        progress_sink=sink,
    )
    log.info("explore.job_done", job_id=job.job_id, **outcome.stats.model_dump(mode="json"))
    return 0


def run_from_settings(settings: WorkerSettings) -> int:  # pragma: no cover - process entry
    """`MODE=explore` with `EXPLORE_JOB_FILE`: run that job file (ADR 0031) instead of joining the pool."""
    assert settings.explore_job_file is not None
    try:
        return asyncio.run(
            run_job(
                settings.explore_job_file,
                settings.explore_out_dir,
                settings,
                replay=False,
                use_llm=settings.explore_use_llm,
            )
        )
    except Exception as exc:
        log.error("explore.job_failed", reason=type(exc).__name__)
        return 1


def main(argv: list[str] | None = None) -> int:  # pragma: no cover - process entry
    parser = argparse.ArgumentParser(prog="demo_agent.explore")
    parser.add_argument("--job", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--replay", action="store_true", help="replay the published playbooks instead")
    parser.add_argument("--no-llm", action="store_true", help="heuristic summaries only (no model calls)")
    args = parser.parse_args(argv)
    try:
        return asyncio.run(
            run_job(args.job, args.out, WorkerSettings(), replay=args.replay, use_llm=not args.no_llm)
        )
    except Exception as exc:
        log.error("explore.job_failed", reason=type(exc).__name__)
        return 1


if __name__ == "__main__":  # pragma: no cover
    sys.exit(main())
