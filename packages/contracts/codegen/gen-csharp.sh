#!/usr/bin/env bash
# Generate C# records from packages/contracts/schemas into DemoAgent.Shared/Contracts.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../../.." && pwd)"
OUT="$ROOT/apps/control-plane/src/DemoAgent.Shared/Contracts"
TMP="$(mktemp -d)"
trap 'rm -rf -- "$TMP"' EXIT

(cd "$ROOT/apps/worker" && uv run python "$ROOT/packages/contracts/codegen/bundle.py" \
  "$ROOT/packages/contracts/schemas" "$TMP/bundle.json" --definitions)
mkdir -p "$OUT"
dotnet run --project "$ROOT/packages/contracts/codegen/CSharpGen" -v q -- "$TMP/bundle.json" "$OUT/Contracts.g.cs"
# Message schemas the control plane validates at runtime (PostProcessing: brief.json, ADR 0019). Copied, because the
# control-plane image is built from apps/control-plane only; a unit test fails when a copy drifts from its source.
mkdir -p "$OUT/Schemas"
for name in brief lead_score; do
  cp "$ROOT/packages/contracts/schemas/messages/$name.json" "$OUT/Schemas/$name.json"
done
