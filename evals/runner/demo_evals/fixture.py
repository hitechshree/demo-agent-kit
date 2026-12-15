"""Private fixture-app processes for eval runs (one per parallel slot; never the shared app on port 4000).

Each process gets a free port and throwaway credentials generated for this run only; they are never logged.
"""

from __future__ import annotations

import asyncio
import os
import secrets
import shutil
import socket
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from dataclasses import dataclass, field
from pathlib import Path

import httpx

REPO_ROOT = Path(__file__).resolve().parents[3]
FIXTURE_APP = REPO_ROOT / "apps" / "fixture-app"
START_TIMEOUT_S = 30.0
HTTP_TIMEOUT_S = 10.0
STOP_TIMEOUT_S = 10.0


class FixtureUnavailable(RuntimeError):
    pass


@dataclass(frozen=True)
class FixtureLogin:
    username: str
    password: str = field(repr=False)


@dataclass
class FixtureApp:
    base_url: str
    login: FixtureLogin
    process: asyncio.subprocess.Process | None = None

    async def reset(self) -> None:
        async with httpx.AsyncClient(timeout=HTTP_TIMEOUT_S) as client:
            (await client.post(f"{self.base_url}/__reset")).raise_for_status()

    async def fetch_as_user(self, paths: list[str]) -> dict[str, tuple[int, str]]:
        """GET each path with a signed-in HTTP session (state checks such as a created invoice)."""
        out: dict[str, tuple[int, str]] = {}
        if not paths:
            return out
        async with httpx.AsyncClient(
            base_url=self.base_url, follow_redirects=True, timeout=HTTP_TIMEOUT_S
        ) as client:
            await client.post("/login", data={"email": self.login.username, "password": self.login.password})
            for path in paths:
                resp = await client.get(path)
                out[path] = (resp.status_code, resp.text)
        return out


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


async def _wait_healthy(url: str, proc: asyncio.subprocess.Process) -> None:
    deadline = asyncio.get_running_loop().time() + START_TIMEOUT_S
    async with httpx.AsyncClient(timeout=1) as client:
        while asyncio.get_running_loop().time() < deadline:
            if proc.returncode is not None:
                raise FixtureUnavailable("fixture app exited during start")
            try:
                if (await client.get(f"{url}/health")).status_code == 200:
                    return
            except httpx.HTTPError:
                pass
            await asyncio.sleep(0.2)
    raise FixtureUnavailable("fixture app did not become healthy")


@asynccontextmanager
async def launch(app_dir: Path = FIXTURE_APP) -> AsyncIterator[FixtureApp]:
    node = shutil.which("node")
    if node is None or not (app_dir / "src" / "main.ts").exists():
        raise FixtureUnavailable("node or apps/fixture-app is not available")
    login = FixtureLogin(username="eval@fixture.test", password=secrets.token_urlsafe(18))
    port = _free_port()
    env = {**os.environ, "PORT": str(port), "FIXTURE_USER": login.username, "FIXTURE_PASS": login.password}
    proc = await asyncio.create_subprocess_exec(  # fixed argv, no shell
        node,
        "src/main.ts",
        cwd=app_dir,
        env=env,
        stdout=asyncio.subprocess.DEVNULL,
        stderr=asyncio.subprocess.DEVNULL,
    )
    url = f"http://127.0.0.1:{port}"
    try:
        await _wait_healthy(url, proc)
        yield FixtureApp(url, login, proc)
    finally:
        if proc.returncode is None:
            proc.terminate()
            try:
                await asyncio.wait_for(proc.wait(), STOP_TIMEOUT_S)
            except TimeoutError:
                proc.kill()
