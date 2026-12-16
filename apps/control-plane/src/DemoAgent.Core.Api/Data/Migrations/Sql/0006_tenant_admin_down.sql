DELETE FROM core.jobs WHERE kind IN ('test_login','test_playbook');
ALTER TABLE core.jobs DROP CONSTRAINT jobs_kind_check;
ALTER TABLE core.jobs ADD CONSTRAINT jobs_kind_check CHECK (kind IN ('explore','playbook_replay'));
DROP INDEX core.users_tenant_sso_subject;
ALTER TABLE core.users DROP COLUMN removed_at, DROP COLUMN invited_at, DROP COLUMN status;
ALTER TABLE core.tenants DROP CONSTRAINT tenants_suspended_at, DROP COLUMN suspended_at, DROP COLUMN status;
