-- 0006: tenant and user administration, worker test jobs (ADR 0041). The number may change when parallel branches
-- are merged.

-- Tenants can be suspended by the ops API (ADR 0041). Only demoagent_ops may change status (the app role's column
-- grants on core.tenants stay name, widget origins and recording switches).
ALTER TABLE core.tenants
  ADD COLUMN status text NOT NULL DEFAULT 'active' CHECK (status IN ('active','suspended')),
  ADD COLUMN suspended_at timestamptz,
  ADD CONSTRAINT tenants_suspended_at CHECK ((status = 'suspended') = (suspended_at IS NOT NULL));

-- Users: invited (no IdP subject yet), active (bound to an IdP subject at first sign-in) or removed (kept for the
-- audit trail and so a still-valid token of a removed user is refused).
ALTER TABLE core.users
  ADD COLUMN status text NOT NULL DEFAULT 'active' CHECK (status IN ('invited','active','removed')),
  ADD COLUMN invited_at timestamptz,
  ADD COLUMN removed_at timestamptz;
CREATE UNIQUE INDEX users_tenant_sso_subject ON core.users(tenant_id, sso_subject) WHERE sso_subject IS NOT NULL;

-- Short worker jobs: login check and playbook test (03-api.md section 4.2), polled through GET /v1/jobs/{id}.
ALTER TABLE core.jobs DROP CONSTRAINT jobs_kind_check;
ALTER TABLE core.jobs ADD CONSTRAINT jobs_kind_check
  CHECK (kind IN ('explore','playbook_replay','test_login','test_playbook'));
