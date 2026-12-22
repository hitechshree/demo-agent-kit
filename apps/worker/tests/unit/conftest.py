"""Shared fixtures for the worker lifecycle tests (task 1.5)."""

from __future__ import annotations

import json
from typing import Any
from uuid import UUID

import pytest

from demo_agent.contracts.models import AssignSession

TENANT_ID = UUID("0193c6a0-0000-7000-8000-000000000001")
SESSION_ID = UUID("0193c6f2-0000-7000-8000-000000000002")
APP_ID = UUID("0193c6a1-0000-7000-8000-000000000003")
MAP_ID = UUID("0193c6b0-0000-7000-8000-000000000004")
PERSONA_ID = UUID("0193c6b5-0000-7000-8000-000000000005")
RULE_ID = UUID("0193c6b9-0000-7000-8000-000000000006")


def assignment_dict(**changes: Any) -> dict[str, Any]:
    value: dict[str, Any] = {
        "message_id": "0193c6f2-0000-7000-8000-0000000000aa",
        "sent_at": "2026-12-15T10:00:00Z",
        "schema_version": 1,
        "session_id": str(SESSION_ID),
        "tenant_id": str(TENANT_ID),
        "app_id": str(APP_ID),
        "map_version_id": str(MAP_ID),
        "persona_id": str(PERSONA_ID),
        "channel": "widget",
        "language_hint": "en",
        "visitor": {"visitor_id": "0193c6f3-0000-7000-8000-000000000007"},
        "livekit": {"url": "ws://livekit:7880", "room": "s_x", "agent_token": "lk-token"},
        "limits": {"max_minutes": 30, "idle_seconds": 180},
        "credential_ref": "dev/fixture/login",
        "worker_token": "worker-jwt",
        "model_routing": {"fast": "ollama/qwen3:4b", "strong": "ollama/qwen3:4b"},
    }
    value.update(changes)
    return value


def context_dict(**app_changes: Any) -> dict[str, Any]:
    app = {
        "id": str(APP_ID),
        "name": "Fixture App",
        "base_url": "http://fixture:4000",
        "url_allowlist": ["http://fixture:4000/**"],
        "login_method": "password",
        "login_url_globs": ["http://fixture:4000/login**"],
        "home_marker": "Dashboard",
        "reset_method": "none",
        "reset_hook_url": None,
        "viewport_width": 1280,
        "viewport_height": 800,
        "zoom_percent": 100,
    }
    app.update(app_changes)
    return {
        "session": {"id": str(SESSION_ID), "channel": "widget", "language": "en", "status": "assigned"},
        "app": app,
        "map": {
            "id": str(MAP_ID),
            "version": 1,
            "pages": [{"page_key": "home", "url_pattern": "/", "title": "Home", "purpose": "start"}],
            "features": [
                {"name": "Reports", "description": "d", "talking_points": None, "page_keys": ["home"]}
            ],
            "forbidden_rules": [
                {
                    "id": str(RULE_ID),
                    "kind": "element",
                    "pattern": {"role": "button", "name_regex": "(?i)delete"},
                },
                {"id": str(RULE_ID), "kind": "url", "pattern": {"glob": "**/billing**"}},
                {"id": str(RULE_ID), "kind": "request", "pattern": {"method": "DELETE", "url_glob": "**"}},
                {"id": str(RULE_ID), "kind": "url", "pattern": {}},
            ],
            "playbooks": [{"id": str(RULE_ID), "intent": "show reports"}],
        },
        "persona": {"id": str(PERSONA_ID), "name": "Eva", "max_minutes": 30},
        "tenant": {"name": "Fixture Co", "recording_enabled": True},
    }


@pytest.fixture
def assignment_json() -> bytes:
    return json.dumps(assignment_dict()).encode()


@pytest.fixture
def assignment() -> AssignSession:
    return AssignSession.model_validate(assignment_dict())
