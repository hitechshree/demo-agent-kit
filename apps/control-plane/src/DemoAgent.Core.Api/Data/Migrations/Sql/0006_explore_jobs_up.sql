-- 0006: background jobs per target app (task 3.1, ADR 0031): explorer runs and nightly playbook replays, with
-- progress for GET /v1/jobs/{id}. The number may change when parallel branches are merged.
CREATE TABLE core.jobs (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid NOT NULL,
  kind text NOT NULL CHECK (kind IN ('explore','playbook_replay')),
  status text NOT NULL DEFAULT 'queued' CHECK (status IN ('queued','running','succeeded','failed','cancelled')),
  trigger text NOT NULL DEFAULT 'manual' CHECK (trigger IN ('manual','schedule')),
  progress jsonb NOT NULL DEFAULT '{}' CHECK (jsonb_typeof(progress) = 'object'),
  result jsonb CHECK (result IS NULL OR jsonb_typeof(result) = 'object'),
  error text CHECK (error IS NULL OR length(error) <= 500),
  draft_map_id uuid,
  created_by uuid,
  created_at timestamptz NOT NULL DEFAULT now(),
  started_at timestamptz,
  finished_at timestamptz,
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id),
  FOREIGN KEY (tenant_id, draft_map_id) REFERENCES core.product_maps(tenant_id, id) ON DELETE SET NULL (draft_map_id),
  FOREIGN KEY (tenant_id, created_by) REFERENCES core.users(tenant_id, id) ON DELETE SET NULL (created_by)
);
-- At most one queued or running job of each kind per app (a second POST /explore answers 409).
CREATE UNIQUE INDEX jobs_one_active_per_app ON core.jobs(app_id, kind) WHERE status IN ('queued','running');
CREATE INDEX jobs_tenant_app_created ON core.jobs(tenant_id, app_id, created_at DESC);
CREATE INDEX jobs_draft_map ON core.jobs(tenant_id, draft_map_id);
CREATE INDEX jobs_created_by ON core.jobs(tenant_id, created_by);

ALTER TABLE core.jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE core.jobs FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON core.jobs
  USING (tenant_id = current_setting('app.tenant_id')::uuid)
  WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON core.jobs TO demoagent_app, demoagent_ops;
