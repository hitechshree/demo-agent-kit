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

# REST API schemas that Core.Api validates at runtime (embedded; the Docker build context is apps/control-plane).
API_OUT="$ROOT/apps/control-plane/src/DemoAgent.Core.Api/Contracts"
mkdir -p "$API_OUT"
cp "$ROOT/packages/contracts/schemas/api/product_map_import.json" "$API_OUT/product_map_import.schema.json"
echo "api schemas -> $API_OUT"
