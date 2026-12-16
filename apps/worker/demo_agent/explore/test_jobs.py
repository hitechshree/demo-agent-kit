"""Test jobs (ADR 0041): a login check or one playbook run, outside any session, reported to Core.Api.

The Orchestrator hands a ready worker a `RunTestJob` (instead of an `AssignSession`) carrying a job
spec built by Core.Api: app settings and login hints, the credential ref (never a credential: it is read
here from the secret store, hard rule 4), the enabled forbidden rules and, for a playbook test, the
playbook in the import format. The job runs through the same browser session, guardrails and
`PlaybookRunner` as the explorer and the nightly replay (no LLM recovery), then the result is posted to
`POST /internal/v1/worker/jobs/result` with the job-scoped worker token. Result messages are fixed
phrases or exception type names, never page text or credentials.

Wiring: the worker's assignment loop (`session/bus.py`, `session/lifecycle.py`) must route a `RunTestJob` to
`handle_test_job` and exit afterwards; see ADR 0041 (follow-up, owned with the session/* changes).
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable
from typing import Any

import httpx
import structlog
from pydantic import BaseModel, ConfigDict, Field, ValidationError

from demo_agent.browser.login import LoginFailedError
from demo_agent.contracts.models import RunTestJob, TestJobKind
from demo_agent.explore.run import AppSpec, ExploreJob, browser_session, run_replay
from demo_agent.providers.secrets import LoginCredential, SecretNotFoundError, SecretStore

log = structlog.get_logger(__name__)

RESULT_PATH = "/internal/v1/worker/jobs/result"
MAX_MESSAGE_BYTES = 64 * 1024
REPORT_TIMEOUT_S = 10.0


class _Model(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class TestJobSpec(_Model):
    app: AppSpec
    credential_ref: str | None = None
    forbidden_rules: tuple[dict[str, Any], ...] = ()
    playbook: dict[str, Any] | None = None


class TestJobOutcome(_Model):
    ok: bool
    message: str = Field(max_length=500)
    failed_step: int | None = None
    steps_done: int | None = None


# A runner gets the job in the explorer's shape and the credential and returns the outcome (fakes in tests).
Runner = Callable[[ExploreJob, LoginCredential | None], Awaitable[TestJobOutcome]]


def parse_test_job(body: bytes) -> RunTestJob | None:
    """A valid RunTestJob or None (oversized, malformed or another message type)."""
    if len(body) > MAX_MESSAGE_BYTES:
        return None
    try:
        return RunTestJob.model_validate_json(body)
    except ValidationError:
        return None


def to_explore_job(message: RunTestJob, spec: TestJobSpec) -> ExploreJob:
    published = {"playbooks": [spec.playbook]} if spec.playbook is not None else None
    return ExploreJob(
        job_id=str(message.job_id),
        tenant_id=str(message.tenant_id),
        app_id=str(message.app_id),
        kind="playbook_replay",
        app=spec.app,
        credential_ref=spec.credential_ref,
        forbidden_rules=spec.forbidden_rules,
        published_map=published,
    )


async def login_runner(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
    """Open the app and sign in exactly as a session does; the session closes at once."""
    async with browser_session(job, credential):
        pass
    return TestJobOutcome(ok=True, message="Signed in and reached the home page.")


async def playbook_runner(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
    report = await run_replay(job, credential=credential)
    if not report.results:
        return TestJobOutcome(ok=False, message="The playbook is not valid for the worker.")
    result = report.results[0]
    if result.ok:
        return TestJobOutcome(ok=True, message="Playbook passed.")
    reason = result.reason[:200] if result.reason else "a step failed"
    return TestJobOutcome(ok=False, message=f"Playbook failed: {reason}", failed_step=result.failed_step)


async def run_test_job(
    message: RunTestJob, secrets: SecretStore, runners: dict[TestJobKind, Runner] | None = None
) -> TestJobOutcome:
    """Run the job; every failure becomes an outcome (never raises for job-level problems)."""
    chosen = runners or {TestJobKind.test_login: login_runner, TestJobKind.test_playbook: playbook_runner}
    try:
        spec = TestJobSpec.model_validate(message.spec)
    except ValidationError:
        return TestJobOutcome(ok=False, message="The job spec is not valid.")
    if message.kind == TestJobKind.test_playbook and spec.playbook is None:
        return TestJobOutcome(ok=False, message="The job names no playbook.")
    credential: LoginCredential | None = None
    if spec.credential_ref:
        try:
            credential = await secrets.get_login(spec.credential_ref)
        except SecretNotFoundError:
            return TestJobOutcome(ok=False, message="No credentials are stored for this app.")
    try:
        return await chosen[message.kind](to_explore_job(message, spec), credential)
    except LoginFailedError as exc:
        return TestJobOutcome(ok=False, message=f"Login failed: {exc}")
    except Exception as exc:  # browser crash, navigation timeout: report the type only
        log.warning("test_job.failed", job_id=str(message.job_id), reason=type(exc).__name__)
        return TestJobOutcome(ok=False, message=f"The job failed ({type(exc).__name__}).")


async def report(
    http: httpx.AsyncClient, core_api_url: str, message: RunTestJob, outcome: TestJobOutcome
) -> bool:
    """Post the outcome with the job token. False (logged) when Core.Api cannot be reached or refuses it."""
    try:
        response = await http.post(
            core_api_url.rstrip("/") + RESULT_PATH,
            json=outcome.model_dump(mode="json"),
            headers={"Authorization": f"Bearer {message.worker_token}"},
            timeout=REPORT_TIMEOUT_S,
        )
    except httpx.HTTPError as exc:
        log.warning("test_job.report_failed", job_id=str(message.job_id), reason=type(exc).__name__)
        return False
    if response.status_code >= 400:
        log.warning("test_job.report_refused", job_id=str(message.job_id), status=response.status_code)
        return False
    return True


async def handle_test_job(
    message: RunTestJob,
    secrets: SecretStore,
    http: httpx.AsyncClient,
    core_api_url: str,
    runners: dict[TestJobKind, Runner] | None = None,
) -> TestJobOutcome:
    """Run and report one test job; the caller exits the worker afterwards (one job, one browser context)."""
    log.info(
        "test_job.started", job_id=str(message.job_id), tenant_id=str(message.tenant_id), kind=message.kind
    )
    outcome = await run_test_job(message, secrets, runners)
    await report(http, core_api_url, message, outcome)
    log.info("test_job.done", job_id=str(message.job_id), tenant_id=str(message.tenant_id), ok=outcome.ok)
    return outcome
