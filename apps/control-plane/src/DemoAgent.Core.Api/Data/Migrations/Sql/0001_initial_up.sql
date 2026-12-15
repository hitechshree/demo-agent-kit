-- 0001 initial schema: core + knowledge (docs/build/02-database.md section 3). Meetings tables come in Phase 2.
-- Runs as demoagent_migrator (table owner). Extensions are created by infra (superuser); IF NOT EXISTS is a no-op here.
-- Deviations from the spec DDL (ADR 0011): every tenant_id references core.tenants, and every reference to another
-- tenant-scoped row is a composite (tenant_id, x_id) foreign key, because FK checks bypass RLS; extra indexes and
-- CHECKs; audit_log is append-only by trigger as well as by privilege.
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS citext;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE SCHEMA core;
CREATE SCHEMA knowledge;
CREATE SCHEMA analytics;

-- ===== core =====
CREATE TABLE core.tenants (
  id uuid PRIMARY KEY,
  name text NOT NULL CHECK (length(name) BETWEEN 2 AND 120),
  slug text NOT NULL UNIQUE CHECK (slug ~ '^[a-z0-9-]{3,40}$'),
  plan text NOT NULL DEFAULT 'starter' CHECK (plan IN ('starter','growth','enterprise','internal')),
  region text NOT NULL DEFAULT 'in' CHECK (region IN ('in','eu','us')),
  monthly_minutes_allowance int NOT NULL DEFAULT 1000 CHECK (monthly_minutes_allowance >= 0),
  hard_stop_at_allowance boolean NOT NULL DEFAULT false,
  data_retention_days int NOT NULL DEFAULT 90 CHECK (data_retention_days BETWEEN 7 AND 3650),
  recording_enabled boolean NOT NULL DEFAULT true,
  meeting_recording_enabled boolean NOT NULL DEFAULT false,
  allowed_widget_origins text[] NOT NULL DEFAULT '{}',
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.users (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  email citext NOT NULL,
  display_name text NOT NULL,
  role text NOT NULL CHECK (role IN ('owner','admin','editor','viewer')),
  sso_subject text,
  last_login_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, email),
  UNIQUE (tenant_id, id)
);

CREATE TABLE core.target_apps (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  name text NOT NULL,
  base_url text NOT NULL CHECK (base_url ~ '^https?://'),
  url_allowlist text[] NOT NULL,
  login_method text NOT NULL CHECK (login_method IN ('password','sso_okta','sso_azure_ad','sso_google','none')),
  credential_ref text NOT NULL,
  login_script jsonb,
  reset_method text NOT NULL DEFAULT 'none' CHECK (reset_method IN ('none','http_hook','playbook')),
  reset_hook_url text,
  reset_playbook_id uuid,
  zoom_percent int NOT NULL DEFAULT 100 CHECK (zoom_percent IN (90,100,110,125,150)),
  viewport_width int NOT NULL DEFAULT 1280 CHECK (viewport_width > 0),
  viewport_height int NOT NULL DEFAULT 800 CHECK (viewport_height > 0),
  status text NOT NULL DEFAULT 'draft' CHECK (status IN ('draft','exploring','ready','disabled')),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id)
);

CREATE TABLE core.product_maps (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid NOT NULL,
  version int NOT NULL,
  status text NOT NULL CHECK (status IN ('draft','published','archived')),
  source text NOT NULL CHECK (source IN ('manual','explorer','import')),
  notes text,
  created_by uuid,
  created_at timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz,
  UNIQUE (app_id, version),
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id),
  FOREIGN KEY (tenant_id, created_by) REFERENCES core.users(tenant_id, id) ON DELETE SET NULL (created_by)
);
CREATE INDEX product_maps_tenant_app ON core.product_maps(tenant_id, app_id);
CREATE UNIQUE INDEX one_published_map_per_app ON core.product_maps(app_id) WHERE status = 'published';

CREATE TABLE core.map_pages (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  map_id uuid NOT NULL,
  page_key text NOT NULL CHECK (page_key ~ '^[a-z0-9_]+(\.[a-z0-9_]+)*$'),
  url_pattern text NOT NULL,
  title text NOT NULL,
  purpose text NOT NULL,
  reach_steps jsonb NOT NULL DEFAULT '[]',
  key_elements jsonb NOT NULL DEFAULT '[]',
  screenshot_ref text,
  UNIQUE (map_id, page_key),
  FOREIGN KEY (tenant_id, map_id) REFERENCES core.product_maps(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX map_pages_tenant_map ON core.map_pages(tenant_id, map_id);

CREATE TABLE core.features (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  map_id uuid NOT NULL,
  name text NOT NULL,
  description text NOT NULL,
  talking_points text[] NOT NULL DEFAULT '{}',
  page_keys text[] NOT NULL DEFAULT '{}',
  audiences text[] NOT NULL DEFAULT '{}',
  priority int NOT NULL DEFAULT 3 CHECK (priority BETWEEN 1 AND 5),
  UNIQUE (map_id, name),
  FOREIGN KEY (tenant_id, map_id) REFERENCES core.product_maps(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX features_tenant_map ON core.features(tenant_id, map_id);

CREATE TABLE core.forbidden_rules (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid NOT NULL,
  kind text NOT NULL CHECK (kind IN ('url','element','request')),
  pattern jsonb NOT NULL,
  reason text NOT NULL,
  enabled boolean NOT NULL DEFAULT true,
  created_at timestamptz NOT NULL DEFAULT now(),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id)
);
CREATE INDEX forbidden_rules_tenant_app ON core.forbidden_rules(tenant_id, app_id);

CREATE TABLE core.playbooks (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid NOT NULL,
  intent text NOT NULL,
  trigger_phrases text[] NOT NULL,
  intent_embedding vector(1536),
  steps jsonb NOT NULL,
  params_schema jsonb,
  success_check jsonb NOT NULL,
  status text NOT NULL DEFAULT 'draft' CHECK (status IN ('draft','published','disabled')),
  version int NOT NULL DEFAULT 1,
  runs int NOT NULL DEFAULT 0,
  successes int NOT NULL DEFAULT 0,
  updated_at timestamptz NOT NULL DEFAULT now(),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id)
);
CREATE INDEX playbooks_tenant_app ON core.playbooks(tenant_id, app_id);
CREATE INDEX playbooks_intent_hnsw ON core.playbooks USING hnsw (intent_embedding vector_cosine_ops);

CREATE TABLE core.personas (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  name text NOT NULL,
  display_title text NOT NULL,
  avatar_ref text,
  voice jsonb NOT NULL,
  languages text[] NOT NULL DEFAULT '{en}',
  default_language text NOT NULL DEFAULT 'en',
  tone text NOT NULL DEFAULT 'friendly_professional' CHECK (tone IN ('friendly_professional','formal','casual')),
  qualification_fields jsonb NOT NULL,
  greeting text,
  disclosure_text jsonb,
  booking_link text,
  max_minutes int NOT NULL DEFAULT 30,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id)
);

CREATE TABLE core.visitors (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  email citext,
  name text,
  company text,
  role text,
  phone text,
  enrichment jsonb NOT NULL DEFAULT '{}',
  first_seen_at timestamptz NOT NULL DEFAULT now(),
  last_seen_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, email),
  UNIQUE (tenant_id, id)
);

CREATE TABLE core.sessions (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid NOT NULL,
  persona_id uuid NOT NULL,
  map_version_id uuid NOT NULL,
  visitor_id uuid,
  channel text NOT NULL CHECK (channel IN ('widget','link','meeting')),
  link_token_id uuid,
  status text NOT NULL CHECK (status IN ('requested','assigned','live','ending','completed','failed')),
  language text NOT NULL DEFAULT 'en',
  languages_used text[] NOT NULL DEFAULT '{}',
  worker_id text,
  region text NOT NULL,
  prompt_version text,
  requested_at timestamptz NOT NULL DEFAULT now(),
  started_at timestamptz,
  ended_at timestamptz,
  end_reason text,
  duration_s int,
  recording_ref text,
  transcript_ref text,
  action_log_ref text,
  usage jsonb,
  cost_usd numeric(10,4),
  client_ip_hash text,
  user_agent text,
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id),
  FOREIGN KEY (tenant_id, persona_id) REFERENCES core.personas(tenant_id, id),
  FOREIGN KEY (tenant_id, map_version_id) REFERENCES core.product_maps(tenant_id, id),
  FOREIGN KEY (tenant_id, visitor_id) REFERENCES core.visitors(tenant_id, id)
);
CREATE INDEX sessions_tenant_visitor ON core.sessions(tenant_id, visitor_id);
CREATE INDEX sessions_tenant_time ON core.sessions(tenant_id, requested_at DESC);

-- Partitioned by month on ts. The spec's `id uuid PRIMARY KEY` is not allowed on a partitioned table (a unique
-- constraint must include the partition key), so the key is (id, ts). Partitions: core.ensure_session_event_partitions.
CREATE TABLE core.session_events (
  id uuid NOT NULL,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  session_id uuid NOT NULL,
  turn_id text,
  ts timestamptz NOT NULL,
  type text NOT NULL,
  actor text NOT NULL,
  payload jsonb NOT NULL,
  latency_ms int,
  trace_id text,
  PRIMARY KEY (id, ts),
  FOREIGN KEY (tenant_id, session_id) REFERENCES core.sessions(tenant_id, id) ON DELETE CASCADE
) PARTITION BY RANGE (ts);
CREATE INDEX session_events_session_ts ON core.session_events (session_id, ts);

CREATE TABLE core.briefs (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  session_id uuid NOT NULL UNIQUE,
  body jsonb NOT NULL,
  lead_score text NOT NULL CHECK (lead_score IN ('hot','warm','cold','disqualified')),
  model text NOT NULL,
  prompt_version text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  crm_sync_status text NOT NULL DEFAULT 'pending' CHECK (crm_sync_status IN ('pending','synced','failed','skipped')),
  crm_sync_detail jsonb,
  FOREIGN KEY (tenant_id, session_id) REFERENCES core.sessions(tenant_id, id)
);
CREATE INDEX briefs_tenant_time ON core.briefs(tenant_id, created_at DESC);

CREATE TABLE core.link_tokens (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid NOT NULL,
  token_hash text NOT NULL UNIQUE,
  prefill jsonb NOT NULL DEFAULT '{}',
  created_by uuid,
  expires_at timestamptz NOT NULL,
  max_uses int NOT NULL DEFAULT 5 CHECK (max_uses >= 1),
  uses int NOT NULL DEFAULT 0 CHECK (uses >= 0),
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id),
  FOREIGN KEY (tenant_id, created_by) REFERENCES core.users(tenant_id, id) ON DELETE SET NULL (created_by)
);
CREATE INDEX link_tokens_tenant_app ON core.link_tokens(tenant_id, app_id);
ALTER TABLE core.sessions ADD FOREIGN KEY (tenant_id, link_token_id) REFERENCES core.link_tokens(tenant_id, id);

CREATE TABLE core.integrations (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  type text NOT NULL CHECK (type IN ('hubspot','salesforce','zoho','freshsales','dynamics','slack','email','calendar_google','calendar_outlook','webhook')),
  config jsonb NOT NULL,
  secret_ref text,
  status text NOT NULL DEFAULT 'connected' CHECK (status IN ('connected','error','disconnected')),
  last_error text,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX integrations_tenant ON core.integrations(tenant_id);

CREATE TABLE core.audit_log (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  actor_user_id uuid,
  action text NOT NULL,
  entity_type text NOT NULL,
  entity_id uuid,
  before jsonb,
  after jsonb,
  ip_hash text,
  at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX audit_log_tenant_time ON core.audit_log(tenant_id, at DESC);

CREATE TABLE core.usage_monthly (
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  month date NOT NULL CHECK (date_trunc('month', month)::date = month),
  minutes numeric(12,2) NOT NULL DEFAULT 0 CHECK (minutes >= 0),
  sessions int NOT NULL DEFAULT 0 CHECK (sessions >= 0),
  meeting_minutes numeric(12,2) NOT NULL DEFAULT 0 CHECK (meeting_minutes >= 0),
  cost_usd numeric(12,4) NOT NULL DEFAULT 0 CHECK (cost_usd >= 0),
  alert_80_sent_at timestamptz,
  alert_100_sent_at timestamptz,
  PRIMARY KEY (tenant_id, month)
);

-- ===== knowledge =====
CREATE TABLE knowledge.sources (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid,
  type text NOT NULL CHECK (type IN ('url','sitemap','file')),
  uri text NOT NULL,
  title text,
  include_globs text[] NOT NULL DEFAULT '{}',
  exclude_globs text[] NOT NULL DEFAULT '{}',
  max_pages int NOT NULL DEFAULT 300,
  status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','ingesting','ready','error')),
  last_ingested_at timestamptz,
  last_error text,
  chunk_count int NOT NULL DEFAULT 0,
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id)
);

CREATE TABLE knowledge.chunks (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  source_id uuid NOT NULL,
  doc_uri text NOT NULL,
  doc_title text,
  heading_path text[],
  text text NOT NULL,
  token_count int NOT NULL,
  language text,
  embedding vector(1536) NOT NULL,
  content_hash text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (source_id, content_hash),
  FOREIGN KEY (tenant_id, source_id) REFERENCES knowledge.sources(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX chunks_tenant_source ON knowledge.chunks(tenant_id, source_id);
CREATE INDEX chunks_embedding_hnsw ON knowledge.chunks USING hnsw (embedding vector_cosine_ops) WITH (m = 16, ef_construction = 64);
CREATE INDEX chunks_text_trgm ON knowledge.chunks USING gin (text gin_trgm_ops);

-- ===== row-level security (02-database.md section 2) =====
ALTER TABLE core.tenants ENABLE ROW LEVEL SECURITY;
ALTER TABLE core.tenants FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON core.tenants
  USING (id = current_setting('app.tenant_id')::uuid)
  WITH CHECK (id = current_setting('app.tenant_id')::uuid);

DO $rls$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY[
    'core.users', 'core.target_apps', 'core.product_maps', 'core.map_pages', 'core.features', 'core.forbidden_rules',
    'core.playbooks', 'core.personas', 'core.visitors', 'core.sessions', 'core.session_events', 'core.briefs',
    'core.link_tokens', 'core.integrations', 'core.audit_log', 'core.usage_monthly',
    'knowledge.sources', 'knowledge.chunks'
  ] LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY tenant_isolation ON %s
      USING (tenant_id = current_setting('app.tenant_id')::uuid)
      WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid)$p$, t);
  END LOOP;
END
$rls$;

-- ===== privileges =====
-- Services (demoagent_app) and cross-tenant jobs (demoagent_ops) read and write rows; only the migrator owns objects.
-- audit_log is append-only for both. Tenants are created by ops (provisioning), never deleted by a service, and
-- services may change only the tenant settings an admin edits (not plan, quota, region or retention).
GRANT USAGE ON SCHEMA core, knowledge, analytics TO demoagent_app, demoagent_ops;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA core, knowledge TO demoagent_app, demoagent_ops;
REVOKE UPDATE, DELETE ON core.audit_log FROM demoagent_app, demoagent_ops;
REVOKE INSERT, UPDATE, DELETE ON core.tenants FROM demoagent_app, demoagent_ops;
GRANT UPDATE (name, allowed_widget_origins, recording_enabled, meeting_recording_enabled, updated_at)
  ON core.tenants TO demoagent_app;
GRANT INSERT, UPDATE ON core.tenants TO demoagent_ops;
-- Later migrations: new tables get the same row privileges (RLS is still required; SchemaTests checks it) and new
-- functions are not executable by PUBLIC unless granted.
ALTER DEFAULT PRIVILEGES IN SCHEMA core, knowledge, analytics
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO demoagent_app, demoagent_ops;
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

-- Append-only also against a mistaken grant: only the owner can drop this trigger.
CREATE FUNCTION core.audit_log_append_only() RETURNS trigger LANGUAGE plpgsql
SET search_path = pg_catalog, pg_temp AS $fn$
BEGIN
  RAISE EXCEPTION 'core.audit_log is append-only' USING ERRCODE = 'insufficient_privilege';
END
$fn$;
CREATE TRIGGER audit_log_no_update_delete BEFORE UPDATE OR DELETE ON core.audit_log
  FOR EACH ROW EXECUTE FUNCTION core.audit_log_append_only();
CREATE TRIGGER audit_log_no_truncate BEFORE TRUNCATE ON core.audit_log
  FOR EACH STATEMENT EXECUTE FUNCTION core.audit_log_append_only();

-- ===== session_events partitions (monthly, UTC) =====
-- SECURITY DEFINER so the ops role can add partitions without owning the table. Partitions are reachable only through
-- core.session_events (RLS is enforced on the parent), so direct privileges on each partition are revoked.
CREATE FUNCTION core.ensure_session_event_partitions(months_ahead int DEFAULT 2) RETURNS int
LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
SET "TimeZone" = 'UTC'
SET lock_timeout = '5s'
AS $fn$
DECLARE
  first_month date := date_trunc('month', now())::date;
  month_start date;
  part text;
  created int := 0;
BEGIN
  IF months_ahead IS NULL OR months_ahead < 0 OR months_ahead > 24 THEN
    RAISE EXCEPTION 'months_ahead must be between 0 and 24';
  END IF;
  -- One caller at a time (several Core.Api replicas, or migrate next to a running service).
  PERFORM pg_advisory_xact_lock(hashtext('core.ensure_session_event_partitions'));
  FOR i IN 0..months_ahead LOOP
    month_start := (first_month + make_interval(months => i))::date;
    part := format('session_events_%s', to_char(month_start, 'YYYY_MM'));
    IF to_regclass(format('core.%I', part)) IS NULL THEN
      EXECUTE format('CREATE TABLE core.%I PARTITION OF core.session_events FOR VALUES FROM (%L) TO (%L)',
                     part, month_start::timestamptz, (month_start + interval '1 month')::timestamptz);
      EXECUTE format('REVOKE ALL ON core.%I FROM PUBLIC, demoagent_app, demoagent_ops', part);
      created := created + 1;
    END IF;
  END LOOP;
  RETURN created;
END
$fn$;
REVOKE ALL ON FUNCTION core.ensure_session_event_partitions(int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION core.ensure_session_event_partitions(int) TO demoagent_ops;

SELECT core.ensure_session_event_partitions(2);
