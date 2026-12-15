-- 0003: meetings schema (docs/build/02-database.md section 3, task 2.1, ADR 0024). Owned by DemoAgent.Meetings.
-- Deviations from the spec DDL (ADR 0024): tenant-safe composite foreign keys as in 0001 (ADR 0011);
-- meeting_url_enc is nullable because the 24 h retention job deletes it (a CHECK keeps it required until left_at);
-- extra columns status_changed_at (waiting-room timeout), buyer_context (handed to the worker) and created_at;
-- provider 'fake' for the keyless transport; one row per provider bot id.
CREATE SCHEMA meetings;

CREATE TABLE meetings.meeting_bots (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  session_id uuid NOT NULL,
  platform text NOT NULL CHECK (platform IN ('zoom','teams','meet')),
  meeting_url_enc bytea,                        -- ASP.NET Data Protection (AES-256-GCM); NULL 24 h after left_at
  provider text NOT NULL DEFAULT 'recall' CHECK (provider IN ('recall','fake')),
  provider_bot_id text CHECK (length(provider_bot_id) BETWEEN 1 AND 200),
  bot_name text NOT NULL CHECK (length(bot_name) BETWEEN 1 AND 100),
  scheduled_join_at timestamptz,
  status text NOT NULL CHECK (status IN ('scheduled','joining','waiting_room','in_call','left','failed')),
  status_changed_at timestamptz NOT NULL DEFAULT now(),
  requested_by uuid,
  admitted_at timestamptz,
  left_at timestamptz,
  leave_reason text CHECK (length(leave_reason) <= 200),
  recording_allowed boolean NOT NULL DEFAULT false,
  buyer_context jsonb,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id),
  UNIQUE (provider, provider_bot_id),
  CHECK (meeting_url_enc IS NOT NULL OR left_at IS NOT NULL),
  CHECK ((status IN ('left','failed')) = (left_at IS NOT NULL)),
  FOREIGN KEY (tenant_id, session_id) REFERENCES core.sessions(tenant_id, id),
  FOREIGN KEY (tenant_id, requested_by) REFERENCES core.users(tenant_id, id) ON DELETE SET NULL (requested_by)
);
CREATE INDEX meeting_bots_tenant_session ON meetings.meeting_bots(tenant_id, session_id);
CREATE INDEX meeting_bots_tenant_requested_by ON meetings.meeting_bots(tenant_id, requested_by);
-- Sweeps: due scheduled joins and waiting-room timeouts; URLs still stored after leaving.
CREATE INDEX meeting_bots_open ON meetings.meeting_bots(status, scheduled_join_at, status_changed_at)
  WHERE status IN ('scheduled','waiting_room');
CREATE INDEX meeting_bots_url_retention ON meetings.meeting_bots(left_at) WHERE meeting_url_enc IS NOT NULL;

CREATE TABLE meetings.participants (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  session_id uuid NOT NULL,
  provider_participant_id text,
  display_name text NOT NULL,
  email citext,
  is_host boolean NOT NULL DEFAULT false,
  first_seen_at timestamptz NOT NULL,
  talk_time_s int NOT NULL DEFAULT 0 CHECK (talk_time_s >= 0),
  UNIQUE (tenant_id, id),
  UNIQUE (session_id, provider_participant_id),
  FOREIGN KEY (tenant_id, session_id) REFERENCES core.sessions(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX participants_tenant_session ON meetings.participants(tenant_id, session_id);

CREATE TABLE meetings.calendar_connections (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  user_id uuid NOT NULL,
  provider text NOT NULL CHECK (provider IN ('google','outlook')),
  token_ref text NOT NULL,                      -- path in the secret store, never the token
  auto_join_rule text NOT NULL DEFAULT 'invited_agent_address'
    CHECK (auto_join_rule IN ('invited_agent_address','external_attendees','manual')),
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, user_id) REFERENCES core.users(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX calendar_connections_tenant_user ON meetings.calendar_connections(tenant_id, user_id);

-- ===== row-level security (02-database.md section 2) =====
DO $rls$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['meetings.meeting_bots', 'meetings.participants', 'meetings.calendar_connections'] LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY tenant_isolation ON %s
      USING (tenant_id = current_setting('app.tenant_id')::uuid)
      WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid)$p$, t);
  END LOOP;
END
$rls$;

-- ===== privileges =====
-- The ops role (BYPASSRLS) is used by the Meetings service only to resolve a provider webhook to its tenant and for the
-- cross-tenant sweeps (due joins, waiting-room timeouts, meeting URL retention); ADR 0024.
GRANT USAGE ON SCHEMA meetings TO demoagent_app, demoagent_ops;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA meetings TO demoagent_app, demoagent_ops;
ALTER DEFAULT PRIVILEGES IN SCHEMA meetings GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO demoagent_app, demoagent_ops;
