REVOKE UPDATE (hard_stop_at_allowance) ON core.tenants FROM demoagent_app;

ALTER TABLE core.tenants NO FORCE ROW LEVEL SECURITY;
UPDATE core.tenants SET monthly_minutes_allowance = 1000 WHERE monthly_minutes_allowance IS NULL;
ALTER TABLE core.tenants FORCE ROW LEVEL SECURITY;
ALTER TABLE core.tenants ALTER COLUMN monthly_minutes_allowance SET DEFAULT 1000;
ALTER TABLE core.tenants ALTER COLUMN monthly_minutes_allowance SET NOT NULL;

DROP INDEX core.sessions_tenant_metered;
ALTER TABLE core.sessions DROP COLUMN metered_at;
