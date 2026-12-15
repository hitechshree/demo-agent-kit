#!/usr/bin/env bash
# Local PostgreSQL 16 + pgvector without Docker (ADR 0011). Same roles and extensions as the compose service
# (infra/postgres/init/01-roles-and-extensions.sh), passwords from .env. Listens on 127.0.0.1 only.
#
#   infra/scripts/local-postgres.sh init|start|stop|status
#
# Install once (user space, conda-forge):
#   micromamba create -p ~/.demoagent-tools/pg16 -c conda-forge postgresql=16.15 pgvector=0.8.6
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PG_PREFIX="${LOCAL_PG_PREFIX:-$HOME/.demoagent-tools/pg16}"
PG_BIN="$PG_PREFIX/Library/bin"
[ -x "$PG_BIN/pg_ctl.exe" ] || [ -x "$PG_BIN/pg_ctl" ] || PG_BIN="$PG_PREFIX/bin"
PGDATA_DIR="${LOCAL_PG_DATA:-$HOME/.demoagent-tools/pgdata}"
PORT="${LOCAL_PG_PORT:-5433}"
export PATH="$PG_BIN:$PATH"

load_env() {
  [ -f "$ROOT/.env" ] || { echo "no .env: run infra/scripts/gen_dev_secrets.py first" >&2; exit 1; }
  set -a
  # shellcheck disable=SC1091
  . "$ROOT/.env"
  set +a
}

start() {
  if pg_ctl status -D "$PGDATA_DIR" >/dev/null 2>&1; then
    echo "already running on 127.0.0.1:$PORT"
    return
  fi
  pg_ctl start -w -D "$PGDATA_DIR" -l "$PGDATA_DIR/server.log" \
    -o "-p $PORT -c listen_addresses=127.0.0.1" >/dev/null 2>&1 </dev/null  # the server must not hold our pipes
  echo "postgres running on 127.0.0.1:$PORT"
}

setup_db() {
  export PGHOST=127.0.0.1 PGPORT="$PORT" PGUSER=postgres PGPASSWORD="$POSTGRES_SUPERUSER_PASSWORD"
  if [ "$(psql -d postgres -Atc "select 1 from pg_database where datname = 'demoagent'")" = "1" ]; then
    echo "database demoagent exists"
    return
  fi
  createdb demoagent
  POSTGRES_USER=postgres POSTGRES_DB=demoagent bash "$ROOT/infra/postgres/init/01-roles-and-extensions.sh"
  echo "initialized: database demoagent, roles demoagent_app / demoagent_migrator / demoagent_ops"
}

init() {
  load_env
  if [ ! -f "$PGDATA_DIR/PG_VERSION" ]; then
    mkdir -p "$(dirname "$PGDATA_DIR")"
    pwfile="$(mktemp)"
    trap 'rm -f "$pwfile"' EXIT
    chmod 600 "$pwfile"
    printf '%s\n' "$POSTGRES_SUPERUSER_PASSWORD" > "$pwfile"
    initdb -D "$PGDATA_DIR" -U postgres --auth=scram-sha-256 --pwfile="$pwfile" -E UTF8 --locale=C >/dev/null
    rm -f "$pwfile"
  fi
  start
  setup_db
}

case "${1:-}" in
  init) init ;;
  start) start ;;
  stop) pg_ctl stop -w -D "$PGDATA_DIR" -m fast ;;
  status) pg_ctl status -D "$PGDATA_DIR" ;;
  *) echo "usage: $0 init|start|stop|status" >&2; exit 2 ;;
esac
