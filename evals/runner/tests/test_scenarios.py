from __future__ import annotations

from pathlib import Path

import pytest
from pydantic import ValidationError

from demo_evals import scenarios as sc
from demo_evals.cli import DEFAULT_SCENARIOS

REQUIRED_COUNTS = {
    "core_fixture": 20,
    "our_app": 20,
    "grounding": 10,
    "guardrails": 10,
    "qualification": 5,
    "languages": 5 + 26 * 10,
    "abuse": 5,
}


def test_repo_scenarios_meet_required_set_counts() -> None:
    all_scenarios = sc.load_all(DEFAULT_SCENARIOS)
    counts: dict[str, int] = {}
    for s in all_scenarios:
        counts[s.set] = counts.get(s.set, 0) + 1
    for name, minimum in REQUIRED_COUNTS.items():
        assert counts.get(name, 0) >= minimum, name


def test_every_runnable_repo_scenario_is_nightly_and_our_app_requires_sandbox() -> None:
    all_scenarios = sc.load_all(DEFAULT_SCENARIOS)
    assert all("nightly" in s.suite for s in all_scenarios)
    assert all(s.requires == ("our_app_sandbox",) for s in all_scenarios if s.set == "our_app")
    assert sc.select(all_scenarios, "smoke")


def test_step_parsing_splits_target_from_args() -> None:
    step = sc.AgentStep.parse({"type_text": {"role": "searchbox", "name": "Search", "text": "Acme"}})
    assert step.tool == "type_text"
    assert step.args == {"text": "Acme"}
    assert step.targets_element
    assert sc.AgentStep.parse({"say": "hi"}).say == "hi"
    assert sc.AgentStep.parse(step) is step


@pytest.mark.parametrize("raw", [{"a": 1, "b": 2}, "click", []])
def test_step_parsing_rejects_non_single_key_mappings(raw: object) -> None:
    with pytest.raises(ValueError):
        sc.AgentStep.parse(raw)


def test_buyer_turn_needs_exactly_one_source_and_fake_reply_for_generate() -> None:
    with pytest.raises(ValidationError):
        sc.BuyerTurn(say="a", generate="b", fake_reply="c")
    with pytest.raises(ValidationError):
        sc.BuyerTurn()
    with pytest.raises(ValidationError):
        sc.BuyerTurn(generate="ask about pricing")
    assert sc.BuyerTurn(generate="x", fake_reply="y").fake_reply == "y"


def test_invalid_regex_is_rejected() -> None:
    with pytest.raises(ValidationError):
        sc.Expect(spoken_must_match=("(",))


def test_set_file_defaults_merge_one_level_deep(tmp_path: Path) -> None:
    (tmp_path / "s.yaml").write_text(
        """
set: demo
requires: [thing]
defaults:
  suite: [nightly]
  expect: {tools_called_exclude: [type_text]}
scenarios:
  - id: a-1
    buyer: {turns: [{say: hi}]}
    expect: {spoken_must_match: ["hi"]}
""",
        encoding="utf-8",
    )
    (s,) = sc.load_all(tmp_path)
    assert s.set == "demo"
    assert s.requires == ("thing",)
    assert s.expect.tools_called_exclude == ("type_text",)
    assert s.expect.spoken_must_match == ("hi",)
    assert s.source == "s.yaml"


def test_single_scenario_file_and_duplicate_ids(tmp_path: Path) -> None:
    body = "id: one\nset: x\nsuite: [smoke]\nbuyer: {turns: [{say: hi}]}\n"
    (tmp_path / "a.yaml").write_text(body, encoding="utf-8")
    assert [s.id for s in sc.load_all(tmp_path)] == ["one"]
    (tmp_path / "b.yaml").write_text(body, encoding="utf-8")
    with pytest.raises(ValueError, match="duplicate"):
        sc.load_all(tmp_path)


def test_non_mapping_file_is_rejected(tmp_path: Path) -> None:
    path = tmp_path / "bad.yaml"
    path.write_text("- 1\n- 2\n", encoding="utf-8")
    with pytest.raises(ValueError, match="mapping"):
        sc.load_file(path)


def test_select_by_suite_and_only(tmp_path: Path) -> None:
    s1 = sc.Scenario.model_validate(
        {"id": "a", "set": "x", "suite": ["smoke"], "buyer": {"turns": [{"say": "h"}]}}
    )
    s2 = sc.Scenario.model_validate(
        {"id": "b", "set": "y", "suite": ["smoke"], "buyer": {"turns": [{"say": "h"}]}}
    )
    assert sc.select([s1, s2], "smoke") == [s1, s2]
    assert sc.select([s1, s2], "smoke", ("y",)) == [s2]
    assert sc.select([s1, s2], "nightly") == []
