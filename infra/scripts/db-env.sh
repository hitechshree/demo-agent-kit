#!/usr/bin/env bash
# Runs a command with host-side database connection strings built from the role passwords in .env.
# .env holds container host names (Host=postgres) and values with ';', so it is read, not sourced.
#   DB_HOST=localhost DB_PORT=5433 infra/scripts/db-env.sh dotnet run --project ... -- migrate
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ENV_FILE="$ROOT/.env"
[ -f "$ENV_FILE" ] || { echo "no .env: run infra/scripts/gen_dev_secrets.py first" >&2; exit 1; }

env_value() {
  local value
  value="$(grep -E "^$1=" "$ENV_FILE" | head -n 1 | cut -d= -f2-)"
  [ -n "$value" ] || { echo "$1 missing in .env" >&2; exit 1; }
  printf '%s' "$value"
}

HOST="${DB_HOST:-localhost}"
PORT="${DB_PORT:-5432}"
BASE="Host=$HOST;Port=$PORT;Database=demoagent"
POSTGRES_CONNECTION="$BASE;Username=demoagent_app;Password=$(env_value POSTGRES_APP_PASSWORD)"
POSTGRES_MIGRATOR_CONNECTION="$BASE;Username=demoagent_migrator;Password=$(env_value POSTGRES_MIGRATOR_PASSWORD)"
POSTGRES_OPS_CONNECTION="$BASE;Username=demoagent_ops;Password=$(env_value POSTGRES_OPS_PASSWORD)"
ENVIRONMENT="$(env_value ENVIRONMENT)"
export POSTGRES_CONNECTION POSTGRES_MIGRATOR_CONNECTION POSTGRES_OPS_CONNECTION ENVIRONMENT
exec "$@"
