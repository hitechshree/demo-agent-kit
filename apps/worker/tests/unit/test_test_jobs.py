"""Test jobs (ADR 0041): spec validation, runners, reporting; TOTP login helpers."""

from __future__ import annotations

import json
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pyotp
import pytest
import respx
from playwright.async_api import Error as PlaywrightError

from demo_agent.browser import login as login_module
from demo_agent.browser.login import LoginFailedError, enter_totp, totp_code
from demo_agent.contracts.models import RunTestJob
from demo_agent.contracts.models import TestJobKind as JobKind
from demo_agent.explore import test_jobs as tj
from demo_agent.explore.replay import ReplayReport, ReplayResult
from demo_agent.explore.run import ExploreJob
from demo_agent.explore.test_jobs import (
    TestJobOutcome,
    handle_test_job,
    report,
    report_stopping,
    run_test_job,
    to_explore_job,
)
from demo_agent.providers.secrets import FakeSecretStore, FileSecretStore, LoginCredential
from demo_agent.session import bus
from demo_agent.session.bus import parse_worker_message

CORE = "http://core.test"
SECRET = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP"
REF = "tenant/t/app/a/login"


def spec(**overrides: Any) -> dict[str, Any]:
    base: dict[str, Any] = {
        "app": {
            "name": "Fixture",
            "base_url": "http://fixture.test",
            "url_allowlist": ["http://fixture.test/**"],
            "login_url_globs": ["http://fixture.test/login**"],
            "home_marker": "Dashboard",
            "viewport_width": 1280,
            "viewport_height": 800,
        },
        "credential_ref": REF,
        "forbidden_rules": [{"kind": "url", "pattern": {"glob": "**/billing**"}, "enabled": True}],
        "playbook": None,
    }
    base.update(overrides)
    return base


def message(kind: JobKind = JobKind.test_login, **spec_overrides: Any) -> RunTestJob:
    return RunTestJob(
        message_id=uuid4(),
        sent_at=datetime.now(UTC),
        schema_version=1,
        job_id=uuid4(),
        tenant_id=uuid4(),
        app_id=uuid4(),
        kind=kind,
        worker_token="job-token",
        spec=spec(**spec_overrides),
    )


SECRETS = FakeSecretStore({REF: LoginCredential("u@x.test", "pw", SECRET)})
PLAYBOOK = {
    "key": "reports",
    "intent": "show reports",
    "trigger_phrases": ["reports"],
    "steps": [{"tool": "navigate", "args": {"page_key": "reports"}}],
    "success_check": {"url_glob": "**/reports"},
}


def test_the_worker_queue_accepts_a_run_test_job_and_rejects_other_bodies() -> None:
    m = message()
    assert parse_worker_message(m.model_dump_json().encode()) == m
    assert parse_worker_message(b"{}") is None
    assert parse_worker_message(b"x" * (bus.MAX_ASSIGN_BYTES + 1)) is None


def test_explore_job_carries_app_rules_and_playbook() -> None:
    m = message(JobKind.test_playbook, playbook=PLAYBOOK)
    job = to_explore_job(m, tj.TestJobSpec.model_validate(m.spec))
    assert job.app.home_marker == "Dashboard"
    assert job.credential_ref == REF
    assert job.published_map == {"playbooks": [PLAYBOOK]}
    assert job.forbidden_rules[0]["kind"] == "url"


async def test_login_job_uses_the_stored_credential_with_totp() -> None:
    seen: list[LoginCredential | None] = []

    async def runner(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
        seen.append(credential)
        return TestJobOutcome(ok=True, message="ok")

    outcome = await run_test_job(message(), SECRETS, {JobKind.test_login: runner})
    assert outcome.ok
    assert seen[0] is not None and seen[0].totp_secret == SECRET


@pytest.mark.parametrize(
    ("msg", "expected"),
    [
        (lambda: message(app={"name": "x"}), "The job spec is not valid."),
        (lambda: message(JobKind.test_playbook), "The job names no playbook."),
        (lambda: message(credential_ref="missing"), "No credentials are stored for this app."),
    ],
)
async def test_bad_jobs_become_failed_outcomes(msg: Any, expected: str) -> None:
    outcome = await run_test_job(msg(), SECRETS)
    assert not outcome.ok
    assert outcome.message == expected


async def test_runner_errors_are_reported_without_details() -> None:
    async def login_fails(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
        raise LoginFailedError("still on the login page after submitting")

    async def crashes(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
        raise RuntimeError("secret page text")

    failed = await run_test_job(message(), SECRETS, {JobKind.test_login: login_fails})
    assert failed.message == "Login failed: still on the login page after submitting"
    crashed = await run_test_job(message(), SECRETS, {JobKind.test_login: crashes})
    assert crashed.message == "The job failed (RuntimeError)."
    assert "secret" not in crashed.message


async def test_login_job_without_credential_ref_runs_anonymously() -> None:
    seen: list[LoginCredential | None] = []

    async def runner(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
        seen.append(credential)
        return TestJobOutcome(ok=True, message="ok")

    await run_test_job(message(credential_ref=None), SECRETS, {JobKind.test_login: runner})
    assert seen == [None]


async def test_playbook_runner_maps_the_replay_report(monkeypatch: pytest.MonkeyPatch) -> None:
    job = to_explore_job(message(), tj.TestJobSpec.model_validate(spec(playbook=PLAYBOOK)))
    reports = [
        ReplayReport(results=(ReplayResult(key="reports", ok=True),)),
        ReplayReport(
            results=(ReplayResult(key="reports", ok=False, failed_step=1, reason="element not found"),)
        ),
        ReplayReport(),
    ]

    async def fake_replay(job: ExploreJob, *, credential: LoginCredential | None) -> ReplayReport:
        return reports.pop(0)

    monkeypatch.setattr(tj, "run_replay", fake_replay)
    assert (await tj.playbook_runner(job, None)).ok
    failed = await tj.playbook_runner(job, None)
    assert (failed.ok, failed.failed_step, failed.message) == (False, 1, "Playbook failed: element not found")
    assert (await tj.playbook_runner(job, None)).message == "The playbook is not valid for the worker."


async def test_login_runner_opens_a_browser_session(monkeypatch: pytest.MonkeyPatch) -> None:
    entered: list[str] = []

    class FakeSession:
        async def __aenter__(self) -> None:
            entered.append("in")

        async def __aexit__(self, *args: object) -> None:
            entered.append("out")

    monkeypatch.setattr(tj, "browser_session", lambda job, credential: FakeSession())
    job = to_explore_job(message(), tj.TestJobSpec.model_validate(spec()))
    assert (await tj.login_runner(job, None)).ok
    assert entered == ["in", "out"]


@respx.mock
async def test_report_posts_the_outcome_with_the_job_token() -> None:
    route = respx.post(CORE + tj.RESULT_PATH).respond(204)
    m = message()
    async with httpx.AsyncClient() as http:
        assert await report(http, CORE + "/", m, TestJobOutcome(ok=False, message="no", failed_step=2))
    request = route.calls.last.request
    assert request.headers["Authorization"] == "Bearer job-token"
    assert json.loads(request.content) == {"ok": False, "message": "no", "failed_step": 2, "steps_done": None}


@respx.mock
async def test_report_failures_are_logged_not_raised() -> None:
    respx.post(CORE + tj.RESULT_PATH).respond(401)
    async with httpx.AsyncClient() as http:
        assert not await report(http, CORE, message(), TestJobOutcome(ok=True, message="ok"))
    respx.post(CORE + tj.RESULT_PATH).mock(side_effect=httpx.ConnectError("down"))
    async with httpx.AsyncClient() as http:
        assert not await report(http, CORE, message(), TestJobOutcome(ok=True, message="ok"))


@respx.mock
async def test_handle_runs_and_reports() -> None:
    route = respx.post(CORE + tj.RESULT_PATH).respond(204)

    async def runner(job: ExploreJob, credential: LoginCredential | None) -> TestJobOutcome:
        return TestJobOutcome(ok=True, message="Signed in.")

    async with httpx.AsyncClient() as http:
        outcome = await handle_test_job(message(), SECRETS, http, CORE, {JobKind.test_login: runner})
    assert outcome.ok and route.called


# --- TOTP (ADR 0041) ---


def test_totp_code_matches_rfc6238() -> None:
    assert totp_code(SECRET, at=59) == pyotp.TOTP(SECRET).at(59)
    assert totp_code("jbsw y3dp ehpk 3pxp jbsw y3dp ehpk 3pxp", at=59) == pyotp.TOTP(SECRET).at(59)


async def test_file_secret_store_reads_the_totp_secret(tmp_path: Path) -> None:
    vault = tmp_path / "vault.json"
    vault.write_text(
        json.dumps(
            {
                "a": {"username": "u", "password": "p", "totp_secret": SECRET},
                "b": {"username": "u", "password": "p"},
            }
        ),
        encoding="utf-8",
    )
    store = FileSecretStore(vault)
    assert (await store.get_login("a")).totp_secret == SECRET
    assert (await store.get_login("b")).totp_secret is None
    assert SECRET not in repr(await store.get_login("a"))


class FakeLocator:
    def __init__(self, page: FakePage, kind: str) -> None:
        self.page, self.kind = page, kind

    @property
    def first(self) -> FakeLocator:
        return self

    async def is_visible(self) -> bool:
        return self.kind in self.page.visible

    async def wait_for(self, state: str, **_: int) -> None:
        if self.kind not in self.page.visible:
            raise PlaywrightError("timeout")

    async def fill(self, value: str) -> None:
        self.page.filled.append((self.kind, value))

    async def click(self) -> None:
        self.page.clicked.append(self.kind)


class FakePage:
    def __init__(self, visible: set[str]) -> None:
        self.visible = visible
        self.filled: list[tuple[str, str]] = []
        self.clicked: list[str] = []

    def locator(self, css: str) -> FakeLocator:
        return FakeLocator(self, "otp_css" if css == login_module.OTP_INPUT_CSS else css)

    def get_by_role(self, role: str, name: Any = None) -> FakeLocator:
        return FakeLocator(self, f"{role}")

    async def wait_for_load_state(self, state: str, **_: int) -> None:
        return None


async def test_enter_totp_fills_a_one_time_code_field() -> None:
    page = FakePage({"otp_css"})
    assert await enter_totp(page, SECRET)  # type: ignore[arg-type]
    kind, code = page.filled[0]
    assert kind == "otp_css" and len(code) == 6 and code.isdigit()
    assert page.clicked == ["button"]


async def test_enter_totp_falls_back_to_a_code_textbox_and_skips_when_absent() -> None:
    named = FakePage({"textbox"})
    assert await enter_totp(named, SECRET)  # type: ignore[arg-type]
    assert named.filled[0][0] == "textbox"
    none = FakePage(set())
    assert not await enter_totp(none, SECRET)  # type: ignore[arg-type]
    assert none.filled == []


@respx.mock
async def test_report_stopping_posts_a_failed_outcome() -> None:
    route = respx.post(f"{CORE}/internal/v1/worker/jobs/result").mock(return_value=httpx.Response(204))
    async with httpx.AsyncClient() as http:
        assert await report_stopping(http, CORE, message())
    body = json.loads(route.calls[0].request.content)
    assert body["ok"] is False and body["message"] == "The worker was stopping; try again."
