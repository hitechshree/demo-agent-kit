#!/usr/bin/env bash
# Roles and extensions per docs/build/02-database.md section 1. Passwords come from the container env (never files).
set -euo pipefail

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  -v db="$POSTGRES_DB" \
  -v app_pw="$POSTGRES_APP_PASSWORD" -v mig_pw="$POSTGRES_MIGRATOR_PASSWORD" -v ops_pw="$POSTGRES_OPS_PASSWORD" <<'SQL'
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS citext;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

-- application role used by services (no BYPASSRLS)
CREATE ROLE demoagent_app LOGIN PASSWORD :'app_pw' NOBYPASSRLS;
-- migration role (owner of tables)
CREATE ROLE demoagent_migrator LOGIN PASSWORD :'mig_pw' NOBYPASSRLS;
-- cross-tenant background jobs only (PostProcessing metering, Orchestrator); every query code-reviewed
CREATE ROLE demoagent_ops LOGIN PASSWORD :'ops_pw' BYPASSRLS;

-- Only our roles may connect or create temp tables; nobody but the migrator creates objects in public.
REVOKE CONNECT, TEMPORARY ON DATABASE :"db" FROM PUBLIC;
GRANT CONNECT ON DATABASE :"db" TO demoagent_app, demoagent_migrator, demoagent_ops;
GRANT CREATE ON DATABASE :"db" TO demoagent_migrator;
ALTER SCHEMA public OWNER TO demoagent_migrator;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
SQL
