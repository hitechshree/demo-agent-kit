"""Contracts: schema self-validation and example round-trip through the generated Pydantic models."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import pytest
from jsonschema import Draft202012Validator
from pydantic import BaseModel
from referencing import Registry
from referencing.jsonschema import DRAFT202012

from demo_agent import contracts as c

SCHEMAS = Path(__file__).resolve().parents[4] / "packages" / "contracts" / "schemas"
EXAMPLES = SCHEMAS.parent / "examples"
BASE_URI = "https://contracts.demoagent.dev/"

EXPECTED_TOOLS = {
    "navigate", "click", "type_text", "select_option", "scroll", "hover", "highlight", "wait", "observe",
    "run_playbook", "search_knowledge", "record_qualification", "book_meeting", "handoff_to_human",
    "end_session",
    "send_meeting_chat", "set_presence", "switch_output", "present_slides", "leave_meeting",
}  # fmt: skip
MEETING_ONLY = {"send_meeting_chat", "set_presence", "switch_output", "present_slides", "leave_meeting"}

EXAMPLE_MODELS: dict[str, type[BaseModel]] = {
    "tool_result": c.ToolResult,
    "observation": c.Observation,
    "assign_session": c.AssignSession,
    "worker_heartbeat": c.WorkerHeartbeat,
    "session_event": c.SessionEvent,
    "session_event_batch": c.SessionEventBatch,
    "session_completed": c.SessionCompleted,
    "brief_ready": c.BriefReady,
    "ingest_knowledge_source": c.IngestKnowledgeSource,
    "brief": c.Brief,
    "meeting_bot_state_changed": c.MeetingBotStateChanged,
    "meeting_command": c.MeetingCommand,
    "assign_explore": c.AssignExplore,
    "explore_job_update": c.ExploreJobUpdate,
}


def _load(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8"))


def _without_id(schema: dict[str, Any]) -> dict[str, Any]:
    # `$id` values are short logical names ("tools/click"); resolve files by path instead.
    return {k: v for k, v in schema.items() if k != "$id"}


def _registry() -> Registry[Any]:
    resources = [
        (f"{BASE_URI}{p.parent.name}/{p.name}", DRAFT202012.create_resource(_without_id(_load(p))))
        for p in sorted(SCHEMAS.glob("*/*.json"))
    ]
    return Registry().with_resources(resources)


def _validator(rel: str) -> Draft202012Validator:
    return Draft202012Validator({"$ref": f"{BASE_URI}{rel}"}, registry=_registry())


ALL_SCHEMAS = sorted(SCHEMAS.glob("*/*.json"))


@pytest.mark.parametrize("path", ALL_SCHEMAS, ids=lambda p: f"{p.parent.name}/{p.name}")
def test_schema_is_valid_draft_2020_12(path: Path) -> None:
    Draft202012Validator.check_schema(_load(path))


def test_all_twenty_tools_exist_with_matching_names() -> None:
    names = {p.stem for p in (SCHEMAS / "tools").glob("*.json") if not p.stem.startswith("_")}
    assert names == EXPECTED_TOOLS


@pytest.mark.parametrize("name", sorted(EXPECTED_TOOLS))
def test_tool_file_matches_tool_definition_shape(name: str) -> None:
    tool = _load(SCHEMAS / "tools" / f"{name}.json")
    _validator("tools/_tool_definition.json").validate(tool)
    assert tool["name"] == name
    assert tool["$id"] == f"tools/{name}"
    Draft202012Validator.check_schema(tool["parameters"])
    expected = ["meeting"] if name in MEETING_ONLY else ["widget", "link", "meeting"]
    assert tool["channels"] == expected


def test_navigate_requires_page_key_or_url() -> None:
    params = _load(SCHEMAS / "tools" / "navigate.json")["parameters"]
    validator = Draft202012Validator(params)
    assert not validator.is_valid({})
    assert validator.is_valid({"page_key": "reports.sales"})
    assert validator.is_valid({"url": "/reports"})
    assert not validator.is_valid({"page_key": "x", "url": "/y"})


def test_click_rejects_extra_properties_like_selectors() -> None:
    params = _load(SCHEMAS / "tools" / "click.json")["parameters"]
    assert not Draft202012Validator(params).is_valid({"element_id": 3, "selector": "#delete"})


def test_error_code_enum_matches_contract_table() -> None:
    assert {e.value for e in c.ErrorCode} == {
        "ELEMENT_NOT_FOUND", "ELEMENT_NOT_VISIBLE", "ELEMENT_DISABLED", "NAVIGATION_BLOCKED", "FORBIDDEN",
        "TIMEOUT", "INVALID_ARGS", "PLAYBOOK_FAILED", "PASSWORD_FIELD", "NOT_AVAILABLE_IN_CHANNEL",
        "RATE_LIMITED", "INTERNAL",
    }  # fmt: skip


def test_every_example_has_a_model() -> None:
    assert {p.stem for p in EXAMPLES.glob("*.json")} == set(EXAMPLE_MODELS)


@pytest.mark.parametrize("name", sorted(EXAMPLE_MODELS))
def test_example_validates_against_schema(name: str) -> None:
    _validator(f"messages/{name}.json").validate(_load(EXAMPLES / f"{name}.json"))


@pytest.mark.parametrize("name", sorted(EXAMPLE_MODELS))
def test_example_round_trips_through_pydantic(name: str) -> None:
    model_type = EXAMPLE_MODELS[name]
    original = model_type.model_validate(_load(EXAMPLES / f"{name}.json"))
    dumped = original.model_dump(mode="json", by_alias=True, exclude_none=True)
    _validator(f"messages/{name}.json").validate(dumped)
    assert model_type.model_validate(dumped) == original


def test_schema_version_other_than_1_is_rejected() -> None:
    data = _load(EXAMPLES / "meeting_command.json") | {"schema_version": 2}
    with pytest.raises(ValueError, match="schema_version"):
        c.MeetingCommand.model_validate(data)


def test_tool_args_models_forbid_unknown_fields() -> None:
    with pytest.raises(ValueError, match="selector"):
        c.ClickArgs.model_validate({"element_id": 1, "selector": "#x"})
    with pytest.raises(ValueError, match="text"):
        c.TypeTextArgs.model_validate({"element_id": 1, "text": "x" * 501})
