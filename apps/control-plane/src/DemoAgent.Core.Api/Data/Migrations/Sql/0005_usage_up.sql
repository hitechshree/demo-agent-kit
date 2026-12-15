-- 0005: usage metering and plans (task 3.5, ADR 0027).
-- core.sessions.metered_at makes metering idempotent: PostProcessing adds a session to core.usage_monthly in the same
-- transaction that sets it, and only while it is NULL.
ALTER TABLE core.sessions ADD COLUMN metered_at timestamptz;
CREATE INDEX sessions_tenant_metered ON core.sessions (tenant_id, ended_at) WHERE metered_at IS NOT NULL;

-- A tenant's allowance is its plan's (PLAN_MINUTES_ALLOWANCE) unless the tenant has its own: NULL = plan default.
-- Rows that still hold the old column default (1000) take their plan's value. FORCE RLS also binds the table owner,
-- so it is lifted for this one statement inside the migration's transaction.
ALTER TABLE core.tenants ALTER COLUMN monthly_minutes_allowance DROP NOT NULL;
ALTER TABLE core.tenants ALTER COLUMN monthly_minutes_allowance DROP DEFAULT;
ALTER TABLE core.tenants NO FORCE ROW LEVEL SECURITY;
UPDATE core.tenants SET monthly_minutes_allowance = NULL WHERE monthly_minutes_allowance = 1000;
ALTER TABLE core.tenants FORCE ROW LEVEL SECURITY;

-- Owners switch the hard stop themselves (PUT /v1/usage/settings); the allowance stays ops-only.
GRANT UPDATE (hard_stop_at_allowance) ON core.tenants TO demoagent_app;
