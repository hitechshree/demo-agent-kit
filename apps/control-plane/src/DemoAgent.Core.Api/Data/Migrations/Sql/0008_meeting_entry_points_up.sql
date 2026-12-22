-- 0008: meeting entry points (task 2.5, ADR 0034): admin console list, Slack /demo-agent, calendar auto-join and the
-- widget's "Join my meeting instead". Owned by DemoAgent.Meetings.
ALTER TABLE meetings.meeting_bots
  ADD COLUMN source text NOT NULL DEFAULT 'api' CHECK (source IN ('api','slack','calendar','widget')),
  ADD COLUMN title text CHECK (length(title) <= 300);  -- calendar event subject; never the meeting URL
CREATE INDEX meeting_bots_tenant_created ON meetings.meeting_bots(tenant_id, created_at DESC);

-- One connection per user and provider; the app the auto-joined bots demo; sync status (no tokens: token_ref only).
ALTER TABLE meetings.calendar_connections
  ADD COLUMN app_id uuid,
  ADD COLUMN status text NOT NULL DEFAULT 'active' CHECK (status IN ('active','error','revoked')),
  ADD COLUMN last_synced_at timestamptz,
  ADD COLUMN last_error text CHECK (length(last_error) <= 200),
  ADD CONSTRAINT calendar_connections_user_provider UNIQUE (tenant_id, user_id, provider),
  ADD CONSTRAINT calendar_connections_app FOREIGN KEY (tenant_id, app_id)
    REFERENCES core.target_apps(tenant_id, id) ON DELETE SET NULL (app_id) NOT VALID;
-- NOT VALID: app_id is new and NULL in every row, so there is nothing to check; validating would run a join on the
-- forced-RLS core.target_apps as the migrator, which has no app.tenant_id. New rows are still checked.

-- Calendar events that matched the auto-join rule, so each event gets at most one bot (moved -> re-scheduled).
CREATE TABLE meetings.calendar_events (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  connection_id uuid NOT NULL,
  provider_event_id text NOT NULL CHECK (length(provider_event_id) BETWEEN 1 AND 1024),
  starts_at timestamptz NOT NULL,
  meeting_bot_id uuid,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id),
  UNIQUE (connection_id, provider_event_id),
  FOREIGN KEY (tenant_id, connection_id) REFERENCES meetings.calendar_connections(tenant_id, id) ON DELETE CASCADE,
  FOREIGN KEY (tenant_id, meeting_bot_id) REFERENCES meetings.meeting_bots(tenant_id, id) ON DELETE SET NULL (meeting_bot_id)
);
CREATE INDEX calendar_events_starts ON meetings.calendar_events(starts_at);

-- Per-tenant entry-point settings: the agent's invite address and the linked Slack workspace.
CREATE TABLE meetings.entry_settings (
  tenant_id uuid PRIMARY KEY REFERENCES core.tenants(id),
  agent_address citext CHECK (length(agent_address) BETWEEN 3 AND 320),
  slack_team_id text UNIQUE CHECK (slack_team_id ~ '^[TE][A-Z0-9]{2,30}$'),
  slack_default_app_id uuid,
  slack_timezone text NOT NULL DEFAULT 'UTC' CHECK (length(slack_timezone) BETWEEN 1 AND 64),
  updated_at timestamptz NOT NULL DEFAULT now(),
  FOREIGN KEY (tenant_id, slack_default_app_id) REFERENCES core.target_apps(tenant_id, id)
    ON DELETE SET NULL (slack_default_app_id)
);

-- Where to post a bot's state changes (Slack response_url, encrypted like meeting URLs; it is a bearer secret).
CREATE TABLE meetings.bot_status_subscriptions (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  meeting_bot_id uuid NOT NULL,
  kind text NOT NULL CHECK (kind IN ('slack_response_url')),
  target_enc bytea NOT NULL,
  uses_left int NOT NULL CHECK (uses_left >= 0),
  expires_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  FOREIGN KEY (tenant_id, meeting_bot_id) REFERENCES meetings.meeting_bots(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX bot_status_subscriptions_bot ON meetings.bot_status_subscriptions(tenant_id, meeting_bot_id);
CREATE INDEX bot_status_subscriptions_expiry ON meetings.bot_status_subscriptions(expires_at);

DO $rls$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['meetings.calendar_events', 'meetings.entry_settings', 'meetings.bot_status_subscriptions'] LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY tenant_isolation ON %s
      USING (tenant_id = current_setting('app.tenant_id')::uuid)
      WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid)$p$, t);
  END LOOP;
END
$rls$;

-- New tables get the schema's default privileges from 0004; granted again explicitly for clarity.
GRANT SELECT, INSERT, UPDATE, DELETE ON meetings.calendar_events, meetings.entry_settings,
  meetings.bot_status_subscriptions TO demoagent_app, demoagent_ops;
