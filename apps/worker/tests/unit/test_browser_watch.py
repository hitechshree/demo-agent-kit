"""Task 1.7: browser crash detection and recovery (04-worker.md section 14, ADR 0030)."""

from __future__ import annotations

from collections.abc import Callable
from typing import Any, cast

import pytest
from playwright.async_api import Page

from demo_agent.knowledge.map_client import ProductMap
from demo_agent.session.browser_watch import BrowserWatch
from demo_agent.session.context import SessionContext
from demo_agent.session.recovery import RELOAD_LINE
from tests.unit.conftest import context_dict


class FakePage:
    def __init__(self, url: str = "http://fixture:4000/reports") -> None:
        self.url = url
        self.closed = False
        self.handlers: dict[str, Callable[[Any], None]] = {}
        self.visits: list[str] = []

    def on(self, event: str, handler: Callable[[Any], None]) -> None:
        self.handlers[event] = handler

    def is_closed(self) -> bool:
        return self.closed

    async def goto(self, url: str, **_: Any) -> None:
        self.visits.append(url)
        self.url = url


class FakeRuntime:
    def __init__(self, state: dict[str, Any] | None = None, fail_state: bool = False) -> None:
        self._page = FakePage()
        self.state = state
        self.fail_state = fail_state
        self.restarts: list[dict[str, Any] | None] = []

    @property
    def page(self) -> Page:
        return cast(Page, self._page)

    @property
    def fake_page(self) -> FakePage:
        return self._page

    async def restart_context(self, storage_state: dict[str, Any] | None = None) -> Page:
        self.restarts.append(storage_state)
        self._page = FakePage("about:blank")
        return self.page

    async def storage_state(self) -> dict[str, Any]:
        if self.fail_state:
            raise RuntimeError("context gone")
        return dict(self.state or {})


def product_map() -> ProductMap:
    return SessionContext.model_validate(context_dict()).product_map()


def watch(runtime: FakeRuntime, relogins: list[str]) -> BrowserWatch:
    async def relogin() -> None:
        relogins.append("login")

    return BrowserWatch(runtime, product_map(), relogin)


@pytest.fixture
def login_page(monkeypatch: pytest.MonkeyPatch) -> list[bool]:
    answers: list[bool] = []

    async def needs_login(_page: Any, _map: Any) -> bool:
        return answers.pop(0) if answers else False

    monkeypatch.setattr("demo_agent.session.browser_watch.needs_login", needs_login)
    return answers


def test_crash_event_and_closed_page_are_detected_and_last_url_is_kept() -> None:
    runtime = FakeRuntime()
    w = watch(runtime, [])
    assert w.crashed() is False
    assert w.last_url == "http://fixture:4000/reports"
    runtime.fake_page.handlers["crash"](runtime.fake_page)
    assert w.crashed() is True
    runtime2 = FakeRuntime()
    w2 = watch(runtime2, [])
    runtime2.fake_page.closed = True
    assert w2.crashed() is True


async def test_recover_restores_saved_login_and_reopens_last_url(login_page: list[bool]) -> None:
    runtime = FakeRuntime(state={"cookies": []})
    relogins: list[str] = []
    w = watch(runtime, relogins)
    await w.save_login()
    assert w.crashed() is False
    said: list[str] = []

    async def say(text: str) -> None:
        said.append(text)

    await w.recover(say)
    assert said == [RELOAD_LINE]
    assert runtime.restarts == [{"cookies": []}]
    assert runtime.fake_page.visits == ["http://fixture:4000/reports"]
    assert relogins == []
    assert w.crashed() is False  # the new page is watched


async def test_recover_without_saved_login_signs_in_again(login_page: list[bool]) -> None:
    runtime = FakeRuntime(fail_state=True)
    relogins: list[str] = []
    w = watch(runtime, relogins)
    await w.save_login()  # failure is tolerated

    async def say(_text: str) -> None:
        return None

    await w.recover(say)
    assert runtime.restarts == [None]
    assert relogins == ["login"]


async def test_expired_saved_login_signs_in_and_returns_to_the_page(login_page: list[bool]) -> None:
    runtime = FakeRuntime(state={"cookies": [1]})
    relogins: list[str] = []
    w = watch(runtime, relogins)
    await w.save_login()
    login_page.append(True)

    async def say(_text: str) -> None:
        return None

    await w.recover(say)
    assert relogins == ["login"]
    assert runtime.fake_page.visits == [w.last_url, w.last_url]
