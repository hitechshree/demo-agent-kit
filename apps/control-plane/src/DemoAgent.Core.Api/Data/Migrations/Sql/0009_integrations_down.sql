DROP TABLE IF EXISTS core.integration_deliveries;
DROP TABLE IF EXISTS core.oauth_states;
ALTER TABLE core.personas DROP COLUMN IF EXISTS booking_provider;
DROP INDEX IF EXISTS core.integrations_one_crm_per_type;
ALTER TABLE core.integrations DROP COLUMN IF EXISTS updated_at;
ALTER TABLE core.integrations DROP CONSTRAINT IF EXISTS integrations_tenant_id_id_key;
