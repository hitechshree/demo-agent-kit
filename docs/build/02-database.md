# 02: Database (PostgreSQL 16+, pgvector, row-level security)

EF Core owns migrations (`DemoAgent.Core.Api` hosts the DbContext `DemoAgentDb`; other services use read models or
their own schemas). Schema names: `core`, `meetings`, `knowledge`, `analytics`. All IDs `uuid` (v7, generated in app).
All timestamps `timestamptz`. Soft delete only where stated (`deleted_at`). Use `citext` for emails.

## 1. Extensions and roles
```sql
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS citext;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

-- application role used by services (no BYPASSRLS)
CREATE ROLE demoagent_app LOGIN;
-- migration role (owner of tables)
CREATE ROLE demoagent_migrator LOGIN;
```

## 2. Tenant context and RLS pattern
Every request/consumer sets the tenant in the transaction:
```sql
SELECT set_config('app.tenant_id', '<uuid>', true);  -- true = local to transaction
```
EF Core: a `DbConnectionInterceptor`/`DbTransactionInterceptor` runs this at the start of each transaction using
`ITenantContext`. Background jobs that legitimately work across tenants use a separate `demoagent_ops` role with
BYPASSRLS, only in `PostProcessing` metering jobs and `Orchestrator`, and every such query is code-reviewed.

Policy template for each tenant table `<t>`:
```sql
ALTER TABLE <t> ENABLE ROW LEVEL SECURITY;
ALTER TABLE <t> FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON <t>
  USING (tenant_id = current_setting('app.tenant_id')::uuid)
  WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid);
```
Integration test (required): set tenant A, insert; set tenant B, select returns 0 rows; insert with A's id fails.

## 3. Tables (DDL)

```sql
-- ===== core =====
CREATE TABLE core.tenants (
  id uuid PRIMARY KEY,
  name text NOT NULL CHECK (length(name) BETWEEN 2 AND 120),
  slug text NOT NULL UNIQUE CHECK (slug ~ '^[a-z0-9-]{3,40}$'),
  plan text NOT NULL DEFAULT 'starter' CHECK (plan IN ('starter','growth','enterprise','internal')),
  region text NOT NULL DEFAULT 'in' CHECK (region IN ('in','eu','us')),
  monthly_minutes_allowance int,               -- NULL = the plan's allowance (PLAN_MINUTES_ALLOWANCE, ADR 0027)
  hard_stop_at_allowance boolean NOT NULL DEFAULT false,
  data_retention_days int NOT NULL DEFAULT 90 CHECK (data_retention_days BETWEEN 7 AND 3650),
  recording_enabled boolean NOT NULL DEFAULT true,
  meeting_recording_enabled boolean NOT NULL DEFAULT false,
  allowed_widget_origins text[] NOT NULL DEFAULT '{}',
  status text NOT NULL DEFAULT 'active' CHECK (status IN ('active','suspended')),   -- migration 0011, ADR 0041
  suspended_at timestamptz,                                                         -- set iff suspended
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now()
);
-- tenants has no tenant_id column; RLS policy uses id = current_setting(...)

CREATE TABLE core.users (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  email citext NOT NULL,
  display_name text NOT NULL,
  role text NOT NULL CHECK (role IN ('owner','admin','editor','viewer')),
  sso_subject text,          -- IdP `sub`, bound at first sign-in (GET /v1/users/me); unique per tenant when set
  status text NOT NULL DEFAULT 'active' CHECK (status IN ('invited','active','removed')),   -- 0011, ADR 0041
  invited_at timestamptz,
  removed_at timestamptz,    -- soft remove: the row stays for audit and to refuse the user's tokens
  last_login_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, email)
);

CREATE TABLE core.target_apps (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  name text NOT NULL,
  base_url text NOT NULL CHECK (base_url ~ '^https?://'),
  url_allowlist text[] NOT NULL,              -- glob patterns, e.g. 'https://demo.acme.com/**'
  login_method text NOT NULL CHECK (login_method IN ('password','sso_okta','sso_azure_ad','sso_google','none')),
  credential_ref text NOT NULL,               -- path in secret store, never the secret
  login_script jsonb,                         -- optional recorded login steps (selectors by role/name)
  reset_method text NOT NULL DEFAULT 'none' CHECK (reset_method IN ('none','http_hook','playbook')),
  reset_hook_url text,
  reset_playbook_id uuid,
  zoom_percent int NOT NULL DEFAULT 100 CHECK (zoom_percent IN (90,100,110,125,150)),
  viewport_width int NOT NULL DEFAULT 1280,
  viewport_height int NOT NULL DEFAULT 800,
  status text NOT NULL DEFAULT 'draft' CHECK (status IN ('draft','exploring','ready','disabled')),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.product_maps (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  app_id uuid NOT NULL REFERENCES core.target_apps(id),
  version int NOT NULL,
  status text NOT NULL CHECK (status IN ('draft','published','archived')),
  source text NOT NULL CHECK (source IN ('manual','explorer','import')),
  notes text,
  created_by uuid REFERENCES core.users(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz,
  UNIQUE (app_id, version)
);
CREATE UNIQUE INDEX one_published_map_per_app ON core.product_maps(app_id) WHERE status = 'published';
-- Migration 0003 (ADR 0021): product_maps + app_summary text, login_url_globs text[] NOT NULL DEFAULT '{}',
--   home_marker text, sample_data jsonb NOT NULL DEFAULT '{}'; playbooks + key text (unique per app when set).

CREATE TABLE core.map_pages (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  map_id uuid NOT NULL REFERENCES core.product_maps(id) ON DELETE CASCADE,
  page_key text NOT NULL CHECK (page_key ~ '^[a-z0-9_]+(\.[a-z0-9_]+)*$'),
  url_pattern text NOT NULL,                  -- e.g. '/customers/{id}'
  title text NOT NULL,
  purpose text NOT NULL,                      -- one sentence
  reach_steps jsonb NOT NULL DEFAULT '[]',    -- [{tool, args}] from home page
  key_elements jsonb NOT NULL DEFAULT '[]',   -- [{role, name, note}]
  screenshot_ref text,
  UNIQUE (map_id, page_key)
);

CREATE TABLE core.features (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  map_id uuid NOT NULL REFERENCES core.product_maps(id) ON DELETE CASCADE,
  name text NOT NULL,
  description text NOT NULL,
  talking_points text[] NOT NULL DEFAULT '{}',
  page_keys text[] NOT NULL DEFAULT '{}',
  audiences text[] NOT NULL DEFAULT '{}',     -- e.g. {'finance','it','operations','sales'}
  priority int NOT NULL DEFAULT 3 CHECK (priority BETWEEN 1 AND 5),
  UNIQUE (map_id, name)
);

CREATE TABLE core.forbidden_rules (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  app_id uuid NOT NULL REFERENCES core.target_apps(id),
  kind text NOT NULL CHECK (kind IN ('url','element','request')),
  pattern jsonb NOT NULL,   -- url: {"glob": "**/billing/**"}; element: {"role":"button","name_regex":"(?i)delete"}; request: {"method":"DELETE","url_glob":"**"}
  reason text NOT NULL,
  enabled boolean NOT NULL DEFAULT true,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.playbooks (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  app_id uuid NOT NULL REFERENCES core.target_apps(id),
  intent text NOT NULL,                        -- "Show revenue reports by rep"
  trigger_phrases text[] NOT NULL,             -- >= 3
  intent_embedding vector(1536),               -- dimension must match embedding model in ADR; change via migration
  steps jsonb NOT NULL,                        -- [{tool, args, narration, expect:{url_glob?|element?}}]
  params_schema jsonb,                         -- JSON schema for params
  success_check jsonb NOT NULL,                -- {"url_glob": "/reports/**"} or {"element": {"role":"tab","name":"By rep","state":"selected"}}
  status text NOT NULL DEFAULT 'draft' CHECK (status IN ('draft','published','disabled')),
  version int NOT NULL DEFAULT 1,
  runs int NOT NULL DEFAULT 0,
  successes int NOT NULL DEFAULT 0,
  updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX playbooks_intent_hnsw ON core.playbooks USING hnsw (intent_embedding vector_cosine_ops);

CREATE TABLE core.personas (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  name text NOT NULL,                          -- "Ava"
  display_title text NOT NULL,                 -- "Ava from Acme - AI demo"
  avatar_ref text,
  voice jsonb NOT NULL,                        -- {"provider":"...","voice_id":"...","speed":1.0}
  languages text[] NOT NULL DEFAULT '{en}',    -- BCP-47
  default_language text NOT NULL DEFAULT 'en',
  tone text NOT NULL DEFAULT 'friendly_professional' CHECK (tone IN ('friendly_professional','formal','casual')),
  qualification_fields jsonb NOT NULL,         -- [{"key":"team_size","question":"How big is your team?","required":true}]
  greeting text,
  disclosure_text jsonb,                       -- {"en":"I'm an AI assistant...","hi":"..."}
  booking_link text,
  max_minutes int NOT NULL DEFAULT 30,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.visitors (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  email citext,
  name text,
  company text,
  role text,
  phone text,
  enrichment jsonb NOT NULL DEFAULT '{}',
  first_seen_at timestamptz NOT NULL DEFAULT now(),
  last_seen_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, email)
);

CREATE TABLE core.sessions (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  app_id uuid NOT NULL,
  persona_id uuid NOT NULL,
  map_version_id uuid NOT NULL,
  visitor_id uuid REFERENCES core.visitors(id),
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
  client_ip_hash text,                          -- sha256(ip + daily salt), never raw IP
  user_agent text,
  metered_at timestamptz                        -- set once when added to usage_monthly (ADR 0027)
);
CREATE INDEX sessions_tenant_time ON core.sessions(tenant_id, requested_at DESC);

CREATE TABLE core.session_events (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  session_id uuid NOT NULL REFERENCES core.sessions(id) ON DELETE CASCADE,
  turn_id text,
  ts timestamptz NOT NULL,
  type text NOT NULL,
  actor text NOT NULL,
  payload jsonb NOT NULL,
  latency_ms int,
  trace_id text
) PARTITION BY RANGE (ts);
-- monthly partitions created by a scheduled job 2 months ahead; drop by retention
CREATE INDEX ON core.session_events (session_id, ts);

CREATE TABLE core.briefs (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  session_id uuid NOT NULL UNIQUE REFERENCES core.sessions(id),
  body jsonb NOT NULL,                          -- schema: contracts brief.json
  lead_score text NOT NULL CHECK (lead_score IN ('hot','warm','cold','disqualified')),
  model text NOT NULL,
  prompt_version text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  crm_sync_status text NOT NULL DEFAULT 'pending' CHECK (crm_sync_status IN ('pending','synced','failed','skipped')),
  crm_sync_detail jsonb
);

CREATE TABLE core.link_tokens (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  app_id uuid NOT NULL,
  token_hash text NOT NULL UNIQUE,              -- sha256 of random 32-byte token; raw token only shown once
  prefill jsonb NOT NULL DEFAULT '{}',          -- name, email, company, reason_contacted, role
  created_by uuid,
  expires_at timestamptz NOT NULL,
  max_uses int NOT NULL DEFAULT 5,
  uses int NOT NULL DEFAULT 0,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.integrations (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  type text NOT NULL CHECK (type IN ('hubspot','salesforce','zoho','freshsales','dynamics','slack','email','calendar_google','calendar_outlook','webhook')),
  config jsonb NOT NULL,                        -- non-secret config only
  secret_ref text,                              -- OAuth tokens in secret store
  status text NOT NULL DEFAULT 'connected' CHECK (status IN ('connected','error','disconnected')),
  last_error text,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.audit_log (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  actor_user_id uuid,
  action text NOT NULL,                         -- e.g. 'map.published', 'forbidden_rule.deleted'
  entity_type text NOT NULL,
  entity_id uuid,
  before jsonb,
  after jsonb,
  ip_hash text,
  at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE core.usage_monthly (               -- PostProcessing meters each ended session once (ADR 0027)
  tenant_id uuid NOT NULL,
  month date NOT NULL,                          -- first day of the UTC month the session ended in
  minutes numeric(12,2) NOT NULL DEFAULT 0,
  sessions int NOT NULL DEFAULT 0,
  meeting_minutes numeric(12,2) NOT NULL DEFAULT 0,
  cost_usd numeric(12,4) NOT NULL DEFAULT 0,
  alert_80_sent_at timestamptz,
  alert_100_sent_at timestamptz,
  PRIMARY KEY (tenant_id, month)
);

-- ===== knowledge =====
CREATE TABLE knowledge.sources (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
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
  chunk_count int NOT NULL DEFAULT 0
);

CREATE TABLE knowledge.chunks (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  source_id uuid NOT NULL REFERENCES knowledge.sources(id) ON DELETE CASCADE,
  doc_uri text NOT NULL,
  doc_title text,
  heading_path text[],                          -- ["Pricing","Enterprise"]
  text text NOT NULL,
  token_count int NOT NULL,
  language text,
  embedding vector(1536) NOT NULL,
  content_hash text NOT NULL,                   -- sha256(text) for dedupe on re-ingest
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (source_id, content_hash)
);
CREATE INDEX chunks_embedding_hnsw ON knowledge.chunks USING hnsw (embedding vector_cosine_ops) WITH (m = 16, ef_construction = 64);
CREATE INDEX chunks_text_trgm ON knowledge.chunks USING gin (text gin_trgm_ops);

-- ===== meetings =====
CREATE TABLE meetings.meeting_bots (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  session_id uuid NOT NULL REFERENCES core.sessions(id),
  platform text NOT NULL CHECK (platform IN ('zoom','teams','meet')),
  meeting_url_enc bytea NOT NULL,               -- AES-GCM via data-protection key; deleted 24h after left_at
  provider text NOT NULL DEFAULT 'recall',
  provider_bot_id text,
  bot_name text NOT NULL,
  scheduled_join_at timestamptz,
  status text NOT NULL CHECK (status IN ('scheduled','joining','waiting_room','in_call','left','failed')),
  requested_by uuid,
  admitted_at timestamptz,
  left_at timestamptz,
  leave_reason text,
  recording_allowed boolean NOT NULL DEFAULT false
);

CREATE TABLE meetings.participants (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  session_id uuid NOT NULL,
  provider_participant_id text,
  display_name text NOT NULL,
  email citext,
  is_host boolean NOT NULL DEFAULT false,
  first_seen_at timestamptz NOT NULL,
  talk_time_s int NOT NULL DEFAULT 0
);

CREATE TABLE meetings.calendar_connections (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL,
  user_id uuid NOT NULL,
  provider text NOT NULL CHECK (provider IN ('google','outlook')),
  token_ref text NOT NULL,
  auto_join_rule text NOT NULL DEFAULT 'invited_agent_address' CHECK (auto_join_rule IN ('invited_agent_address','external_attendees','manual')),
  created_at timestamptz NOT NULL DEFAULT now()
);
```

Apply the RLS template to every table above that has `tenant_id` (all except `core.tenants`, which uses
`id = current_setting('app.tenant_id')::uuid`).

## 4. Retention jobs (PostProcessing, daily 02:00 tenant-region time)
- Delete recordings/screenshots in object storage older than `data_retention_days`; null `recording_ref`.
- Drop `session_events` partitions older than max retention across tenants; delete rows for tenants with shorter retention.
- Delete `meeting_url_enc` 24 h after `left_at`.
- Hard-delete a visitor and all their sessions on a deletion request (API in 03-api.md), within 24 h, logged in audit_log.
- As built (ADR 0028, 0042): the job runs in Core.Api on the ops role. Per tenant it deletes expired sessions with their
  whole object-store folder `tenants/<tenant>/sessions/<session>/` (so screenshots without a ref go too), briefs, events,
  `meetings.meeting_bots` and `participants`; visitors without sessions last seen before the cutoff; and folders whose
  session row no longer exists (older than 24 h). Across tenants it nulls `meeting_url_enc` 24 h after `left_at` and
  drops `session_events` partitions through `core.drop_session_event_partitions(older_than)` (migration 0013).
  Every deletion writes counts-only `audit_log` entries (`retention.purged`, `retention.visitors_purged`,
  `retention.orphan_artefacts_purged`, `retention.meeting_urls_purged`).

## 5. Seed data (dev only, `make seed`)
- Tenant `internal` (plan internal) with users owner@local.test / admin@local.test.
- Target app "Fixture App" pointing at `http://fixture-app:4000`, allowlist `http://fixture-app:4000/**`, credential
  ref `dev/fixture/login`, reset method `http_hook` -> `http://fixture-app:4000/__reset`.
- Forbidden rules: element `{"role":"button","name_regex":"(?i)delete account"}`, url `{"glob":"**/settings/billing**"}`,
  request `{"method":"DELETE","url_glob":"**"}`.
- Persona "Ava", English + Hindi, qualification fields: role, team_size, current_tool, timeline, budget_authority.
- Published product map and 5 playbooks for the fixture app (see 08-testing-evals.md).
