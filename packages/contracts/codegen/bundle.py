"""Bundle every schema into one JSON Schema document with $defs, for code generators.

- messages/<name>.json -> $defs/<Title>; `$ref: "<name>.json"` is rewritten to `#/$defs/<Title>`.
- tools/<name>.json    -> $defs/<PascalName>Args from the tool's `parameters` (the arguments the LLM sends).
The bundle is a build artefact (written to a temp path); the per-file schemas stay the source of truth.

Usage: python bundle.py <schemas_dir> <out_file> [--definitions]
  --definitions  use the draft-07 `definitions` keyword instead of `$defs` (NJsonSchema needs it).
"""

from __future__ import annotations

import json
import sys
from pathlib import Path
from typing import Any

JsonObj = dict[str, Any]


def pascal(snake: str) -> str:
    return "".join(part.capitalize() for part in snake.split("_"))


def _rewrite_refs(node: Any, titles: dict[str, str], defs_key: str) -> Any:
    if isinstance(node, dict):
        out: JsonObj = {}
        for key, value in node.items():
            if key == "$ref" and isinstance(value, str) and value.endswith(".json"):
                stem = Path(value).stem
                out[key] = f"#/{defs_key}/{titles[stem]}"
            else:
                out[key] = _rewrite_refs(value, titles, defs_key)
        return out
    if isinstance(node, list):
        return [_rewrite_refs(item, titles, defs_key) for item in node]
    return node


def bundle(schemas_dir: Path, defs_key: str = "$defs") -> JsonObj:
    messages = {p.stem: json.loads(p.read_text(encoding="utf-8")) for p in sorted((schemas_dir / "messages").glob("*.json"))}
    titles = {stem: schema["title"] for stem, schema in messages.items()}
    defs: JsonObj = {}
    for stem, schema in messages.items():
        body = {k: v for k, v in schema.items() if k not in ("$schema", "$id")}
        defs[titles[stem]] = _rewrite_refs(body, titles, defs_key)
    for path in sorted((schemas_dir / "tools").glob("*.json")):
        if path.stem.startswith("_"):
            continue
        tool = json.loads(path.read_text(encoding="utf-8"))
        params = dict(tool["parameters"])
        params.pop("oneOf", None)  # "one of page_key/url" is enforced by the executor, not by generated types
        params["title"] = f"{pascal(tool['name'])}Args"
        params["description"] = f"Arguments of tool `{tool['name']}`."
        defs[params["title"]] = params
    return {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "title": "Contracts",
        "description": "Bundle of all contracts (generated).",
        "type": "object",
        "properties": {name: {"$ref": f"#/{defs_key}/{name}"} for name in sorted(defs)},
        defs_key: defs,
    }


def main() -> None:
    schemas_dir, out_file = Path(sys.argv[1]), Path(sys.argv[2])
    defs_key = "definitions" if "--definitions" in sys.argv[3:] else "$defs"
    out_file.write_text(json.dumps(bundle(schemas_dir, defs_key), indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
