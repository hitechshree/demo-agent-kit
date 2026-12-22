-- 0009: integrations (task 3.3, ADR 0026). OAuth install state, a delivery log for CRM syncs and outbound webhooks,
-- and the booking provider per persona. Every new table has tenant_id, forced RLS and the tenant policy.
-- Written as 0004 on the task branch; renumbered to 0009 when merged after main's 0004-0008.

-- Composite references need (tenant_id, id) unique on the parent (ADR 0011 decision 3).
ALTER TABLE core.integrations ADD CONSTRAINT integrations_tenant_id_id_key UNIQUE (tenant_id, id);
ALTER TABLE core.integrations ADD COLUMN updated_at timestamptz NOT NULL DEFAULT now();
-- One live connection per CRM type and tenant (webhooks, email and Slack may have several).
CREATE UNIQUE INDEX integrations_one_crm_per_type ON core.integrations(tenant_id, type)
  WHERE type IN ('hubspot','salesforce','zoho','freshsales') AND status <> 'disconnected';

-- Booking provider of a persona's booking_link (book_meeting tool). 'link' = any https link.
ALTER TABLE core.personas
  ADD COLUMN booking_provider text NOT NULL DEFAULT 'link'
    CHECK (booking_provider IN ('link','hubspot_meetings','calendly','google_calendar'));

-- Pending OAuth installs. The browser carries a random state; only its SHA-256 is stored. Single use (deleted when
-- the callback consumes it), 10 minutes. The PKCE verifier never leaves the server except to the token endpoint.
CREATE TABLE core.oauth_states (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  type text NOT NULL CHECK (type IN ('hubspot','salesforce','zoho')),
  state_hash text NOT NULL UNIQUE CHECK (state_hash ~ '^[0-9a-f]{64}$'),
  code_verifier text NOT NULL CHECK (length(code_verifier) BETWEEN 43 AND 128),
  created_by uuid,
  expires_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX oauth_states_tenant ON core.oauth_states(tenant_id);
CREATE INDEX oauth_states_expires ON core.oauth_states(expires_at);

-- Delivery log: one row per (integration, event). CRM syncs (kind crm, event brief.ready, event_id = brief_id) and
-- outbound webhooks (kind webhook; payload is exactly the signed body). Webhook rows are retried on a schedule
-- (next_attempt_at, lease locked_until) and end as succeeded or failed (dead-lettered, retriable from the API).
CREATE TABLE core.integration_deliveries (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  integration_id uuid NOT NULL,
  kind text NOT NULL CHECK (kind IN ('crm','webhook')),
  event_type text NOT NULL CHECK (event_type ~ '^[a-z_]+(\.[a-z_]+)+$'),
  event_id uuid NOT NULL,
  session_id uuid,
  payload jsonb,
  status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','succeeded','failed','skipped')),
  attempts int NOT NULL DEFAULT 0 CHECK (attempts >= 0),
  next_attempt_at timestamptz,
  locked_until timestamptz,
  last_status_code int CHECK (last_status_code BETWEEN 100 AND 599),
  last_error text CHECK (length(last_error) <= 500),
  external_id text CHECK (length(external_id) <= 200),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz,
  UNIQUE (integration_id, event_id),
  FOREIGN KEY (tenant_id, integration_id) REFERENCES core.integrations(tenant_id, id) ON DELETE CASCADE,
  CHECK (kind <> 'webhook' OR payload IS NOT NULL)
);
CREATE INDEX integration_deliveries_tenant_time ON core.integration_deliveries(tenant_id, created_at DESC, id DESC);
CREATE INDEX integration_deliveries_integration ON core.integration_deliveries(tenant_id, integration_id);
CREATE INDEX integration_deliveries_session ON core.integration_deliveries(tenant_id, session_id);
CREATE INDEX integration_deliveries_due ON core.integration_deliveries(next_attempt_at)
  WHERE status = 'pending' AND kind = 'webhook';

DO $rls$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['core.oauth_states', 'core.integration_deliveries'] LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY tenant_isolation ON %s
      USING (tenant_id = current_setting('app.tenant_id')::uuid)
      WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid)$p$, t);
  END LOOP;
END
$rls$;

-- Default privileges of 0001 cover row access for the app and ops roles; stated here so the grant does not depend
-- on which role ran the migration.
GRANT SELECT, INSERT, UPDATE, DELETE ON core.oauth_states, core.integration_deliveries TO demoagent_app, demoagent_ops;
