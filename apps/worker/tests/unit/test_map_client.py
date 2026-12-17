"""Map files: the import/export format v1 (ADR 0021) and the Phase 0 worker format load the same map."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import pytest
from jsonschema import Draft202012Validator
from pydantic import ValidationError

from demo_agent.knowledge.map_client import (
    ForbiddenRules,
    MapImportDocument,
    from_import_document,
    load_map,
)

ROOT = Path(__file__).resolve().parents[4]
SCHEMA = ROOT / "packages" / "contracts" / "schemas" / "api" / "product_map_import.json"
SEED = ROOT / "apps" / "control-plane" / "src" / "DemoAgent.Core.Api" / "Seed" / "fixture-app.seed.json"
LEGACY = ROOT / "apps" / "worker" / "demo_agent" / "spikes" / "fixture_map.json"
BASE = "http://app.test"


def _minimal(**extra: Any) -> dict[str, Any]:
    return {
        "format_version": 1,
        "pages": [{"page_key": "home", "url_pattern": "/", "title": "Home"}],
        **extra,
    }


def _write(tmp_path: Path, doc: dict[str, Any]) -> Path:
    path = tmp_path / "map.json"
    path.write_text(json.dumps(doc), encoding="utf-8")
    return path


def test_schema_is_valid_and_accepts_the_seed() -> None:
    schema = json.loads(SCHEMA.read_text(encoding="utf-8"))
    Draft202012Validator.check_schema(schema)
    errors = list(Draft202012Validator(schema).iter_errors(json.loads(SEED.read_text(encoding="utf-8"))))
    assert errors == []


def test_schema_rejects_selectors_shapes_it_can_express() -> None:
    schema = json.loads(SCHEMA.read_text(encoding="utf-8"))
    bad = _minimal(pages=[{"page_key": "Bad Key", "url_pattern": "/", "title": "x"}], extra_field=1)
    paths = {tuple(e.absolute_path) for e in Draft202012Validator(schema).iter_errors(bad)}
    assert ("pages", 0, "page_key") in paths
    assert () in paths  # additionalProperties at the root


def test_seed_in_import_format_matches_the_phase0_fixture_map() -> None:
    imported = load_map(SEED, BASE)
    legacy = load_map(LEGACY, BASE)
    assert imported.app_name == legacy.app_name
    assert imported.app_summary == legacy.app_summary
    assert imported.base_url == legacy.base_url
    assert imported.login_url_globs == legacy.login_url_globs == (f"{BASE}/login**",)
    assert imported.home_marker == legacy.home_marker == "Dashboard"
    assert imported.pages == legacy.pages
    assert imported.features == legacy.features
    assert imported.playbooks == legacy.playbooks
    assert imported.sample_data == legacy.sample_data

    def strip_ids(rules: ForbiddenRules) -> dict[str, Any]:
        dumped = rules.model_dump()
        for kind in ("elements", "urls", "requests"):
            for rule in dumped[kind]:
                rule.pop("id")
        return dumped

    assert strip_ids(imported.forbidden) == strip_ids(legacy.forbidden)
    assert imported.page_for("/customers/42") == legacy.page_for("/customers/42")


def test_rule_ids_are_positional_and_disabled_rules_are_dropped(tmp_path: Path) -> None:
    doc = _minimal(
        app={"name": "Acme", "base_url": "https://acme.test/", "url_allowlist": ["https://acme.test/**"]},
        forbidden_rules=[
            {"kind": "url", "pattern": {"glob": "**/billing**"}, "reason": "r", "enabled": False},
            {"kind": "url", "pattern": {"glob": "**/admin**"}, "reason": "r"},
            {"kind": "request", "pattern": {"method": "DELETE", "url_glob": "**"}, "reason": "r"},
        ],
    )
    product_map = load_map(_write(tmp_path, doc))
    assert product_map.base_url == "https://acme.test"
    assert product_map.url_allowlist == ("https://acme.test/**",)
    assert [r.id for r in product_map.forbidden.urls] == ["fr-url-1"]
    assert [r.id for r in product_map.forbidden.requests] == ["fr-request-2"]


def test_base_url_comes_from_the_argument_when_the_document_has_no_app(tmp_path: Path) -> None:
    product_map = load_map(_write(tmp_path, _minimal()), base_url=BASE + "/")
    assert product_map.base_url == BASE
    assert product_map.url_allowlist == (f"{BASE}/**", BASE)
    assert product_map.app_name == "Target app"
    with pytest.raises(ValueError, match="base_url"):
        from_import_document(MapImportDocument.model_validate(_minimal()))


def test_placeholders_need_a_base_url() -> None:
    with pytest.raises(ValueError, match="base_url"):
        load_map(SEED)


def test_invalid_documents_are_rejected(tmp_path: Path) -> None:
    with pytest.raises(ValidationError):
        load_map(_write(tmp_path, _minimal(format_version=2)), BASE)
    with pytest.raises(ValidationError):
        load_map(_write(tmp_path, _minimal(pages=[])), BASE)
    with pytest.raises(ValidationError):
        load_map(_write(tmp_path, _minimal(surprise=True)), BASE)
    mismatched = _minimal(forbidden_rules=[{"kind": "url", "pattern": {"method": "GET"}, "reason": "r"}])
    with pytest.raises(ValueError, match="does not fit"):
        load_map(_write(tmp_path, mismatched), BASE)
