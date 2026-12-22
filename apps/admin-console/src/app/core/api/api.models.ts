/**
 * Core.Api shapes (snake_case JSON). Request bodies mirror packages/contracts/schemas/api/openapi.json
 * (components.schemas); response shapes mirror the C# records in apps/control-plane/src/DemoAgent.Core.Api/Endpoints,
 * because the OpenAPI document does not describe responses yet. `api.models.spec.ts` checks request keys against it.
 */

export type JsonValue = string | number | boolean | null | JsonValue[] | { [key: string]: JsonValue };
export type JsonObject = Record<string, JsonValue>;

export type SessionChannel = 'widget' | 'link' | 'meeting';

export interface SessionVisitorInfo {
  id: string;
  name: string | null;
  email: string | null;
  company: string | null;
}

export interface SessionSummary {
  id: string;
  app_id: string;
  channel: string;
  status: string;
  language: string;
  requested_at: string;
  started_at: string | null;
  ended_at: string | null;
  end_reason: string | null;
  duration_s: number | null;
  lead_score: string | null;
  visitor: SessionVisitorInfo | null;
}

export interface SessionLinks {
  recording: string | null;
  transcript: string | null;
  action_log: string | null;
}

/** GET /v1/sessions/{id}. `brief` follows packages/contracts/schemas/messages/brief.json once PostProcessing writes it. */
export interface SessionDetail {
  session: SessionSummary;
  brief: Brief | null;
  links: SessionLinks;
}

export interface SessionPage {
  items: SessionSummary[];
  next_cursor: string | null;
}

export interface SessionEvent {
  id: string;
  turn_id: string | null;
  ts: string;
  type: string;
  actor: string;
  payload: JsonObject;
  latency_ms: number | null;
}

export interface SessionEventPage {
  items: SessionEvent[];
  next_after: string | null;
}

export interface SessionFilter {
  from?: string;
  to?: string;
  channel?: string;
  lead_score?: string;
  q?: string;
}

/** Subset of messages/brief.json the console renders; every field is optional so a partial brief still shows. */
export interface Brief {
  summary?: string;
  use_case?: string | null;
  lead_score?: string;
  lead_score_reasons?: string[];
  next_step?: string | null;
  follow_up_question?: string | null;
  language?: string;
  buyer?: { name?: string | null; email_masked?: string | null; company?: string | null; role?: string | null };
  features_viewed?: (string | Record<string, JsonValue>)[];
  questions?: (string | Record<string, JsonValue>)[];
  objections?: (string | Record<string, JsonValue>)[];
  open_questions?: (string | Record<string, JsonValue>)[];
  qualification?: Record<string, JsonValue>;
}

export interface AppRequest {
  name: string;
  base_url: string;
  url_allowlist: string[];
  login_method: string;
  reset_method: string | null;
  reset_hook_url: string | null;
  zoom_percent: number | null;
  viewport_width: number | null;
  viewport_height: number | null;
  /** App login hints (ADR 0041); omitted or null keeps the stored value. */
  login_url_globs?: string[] | null;
  home_marker?: string | null;
}

export interface TargetApp {
  id: string;
  name: string;
  base_url: string;
  url_allowlist: string[];
  login_method: string;
  reset_method: string;
  reset_hook_url: string | null;
  zoom_percent: number;
  viewport_width: number;
  viewport_height: number;
  status: string;
  has_credentials: boolean;
  created_at: string;
  updated_at: string;
}

export interface MapPage {
  page_key: string;
  url_pattern: string;
  title: string;
  purpose: string;
  reach_steps: JsonValue;
  key_elements: JsonValue;
  screenshot_ref: string | null;
}

export interface Feature {
  name: string;
  description: string;
  talking_points: string[] | null;
  page_keys: string[];
  audiences: string[] | null;
  priority: number | null;
}

export interface ForbiddenRule {
  id: string;
  kind: string;
  pattern: JsonValue;
  reason: string;
  enabled: boolean;
}

/** Body of PUT /v1/apps/{id}/maps/{version} (openapi MapRequest). */
export interface MapRequest {
  notes: string | null;
  pages: MapPage[];
  features: Feature[];
}

export interface MapSummary {
  id: string;
  version: number;
  status: string;
  source: string;
  notes: string | null;
  created_at: string;
  published_at: string | null;
}

export interface ProductMap extends MapRequest {
  id: string;
  app_id: string;
  version: number;
  status: string;
  source: string;
  created_at: string;
  published_at: string | null;
  forbidden_rules: ForbiddenRule[];
}

/** A map read together with its ETag (needed as If-Match on the next PUT). */
export interface VersionedMap {
  map: ProductMap;
  etag: string | null;
}

export interface QualificationField {
  key: string;
  question: string;
  required: boolean;
  order: number;
}

export interface PersonaRequest {
  name: string;
  display_title: string;
  avatar_ref: string | null;
  voice: JsonObject;
  languages: string[] | null;
  default_language: string | null;
  tone: string | null;
  qualification_fields: JsonValue[];
  greeting: string | null;
  disclosure_text: JsonValue;
  booking_link: string | null;
  max_minutes: number | null;
  /** link (default), hubspot_meetings, calendly or google_calendar (ADR 0026); null keeps the default. */
  booking_provider?: string | null;
  /** Opening slides for meetings (ADR 0032); the console has no deck UI yet, so it never sends this. */
  meeting_slides?: MeetingSlidesOption | null;
}

export interface MeetingSlidesOption {
  deck_id: string;
  from_slide: number;
  to_slide: number;
}

export interface Persona {
  id: string;
  name: string;
  display_title: string;
  avatar_ref: string | null;
  voice: JsonObject;
  languages: string[];
  default_language: string;
  tone: string;
  qualification_fields: JsonValue[];
  greeting: string | null;
  disclosure_text: JsonValue;
  booking_link: string | null;
  max_minutes: number;
  created_at: string;
  /** Always sent by Core.Api (ADR 0026); optional here so older fixtures stay valid. */
  booking_provider?: string;
}

export interface KnowledgeSourceRequest {
  app_id: string | null;
  type: string;
  uri: string;
  title: string | null;
  include_globs: string[] | null;
  exclude_globs: string[] | null;
  max_pages: number | null;
}

export interface KnowledgeSource {
  id: string;
  app_id: string | null;
  type: string;
  uri: string;
  title: string | null;
  include_globs: string[];
  exclude_globs: string[];
  max_pages: number;
  status: string;
  last_ingested_at: string | null;
  last_error: string | null;
  chunk_count: number;
}

/** GET /v1/apps/{id}/onboarding (ADR 0033). Step keys in checklist order. */
export type OnboardingStepKey = 'app' | 'credentials' | 'map' | 'persona' | 'knowledge' | 'widget';

export interface OnboardingStep {
  key: OnboardingStepKey;
  done: boolean;
  done_at: string | null;
  detail: string;
}

export interface OnboardingStatus {
  app_id: string;
  started_at: string;
  live_at: string | null;
  time_to_live_s: number | null;
  elapsed_s: number;
  completed_steps: number;
  total_steps: number;
  steps: OnboardingStep[];
}

/** Body of PUT /v1/apps/{id}/credentials; never echoed back. */
export interface CredentialsRequest {
  username: string;
  password: string;
  totp_secret: string | null;
}

/** Body of POST/PUT /v1/apps/{appId}/forbidden-rules. */
export interface ForbiddenRuleRequest {
  kind: 'url' | 'element' | 'request';
  pattern: JsonObject;
  reason: string;
  enabled: boolean | null;
}

export interface LinkPrefill {
  name: string | null;
  email: string | null;
  company: string | null;
  role: string | null;
  reason_contacted: string | null;
}

/** Body of POST /v1/links. */
export interface LinkRequest {
  app_id: string;
  prefill: LinkPrefill | null;
  expires_in_days: number | null;
  max_uses: number | null;
}

/** POST /v1/links response: the URL carries the token and is shown once. */
export interface CreatedLink {
  id: string;
  url: string;
  token_shown_once: boolean;
  expires_at: string;
  max_uses: number;
}

/** GET /v1/links row (no token). */
export interface LinkSummary {
  id: string;
  app_id: string;
  prefill: Partial<LinkPrefill>;
  created_at: string;
  expires_at: string;
  max_uses: number;
  uses: number;
}

export interface AuditActor {
  id: string;
  email: string;
  display_name: string;
}

export interface AuditEntry {
  id: string;
  at: string;
  action: string;
  entity_type: string;
  entity_id: string | null;
  actor: AuditActor | null;
  before: JsonValue;
  after: JsonValue;
}

export interface AuditPage {
  items: AuditEntry[];
  next_cursor: string | null;
}

export interface AuditFilter {
  from?: string;
  to?: string;
  action?: string;
  entity_type?: string;
}

/** GET /v1/leads row: a visitor with their latest brief. */
export interface Lead {
  visitor_id: string;
  name: string | null;
  email: string | null;
  company: string | null;
  role: string | null;
  first_seen_at: string;
  last_seen_at: string;
  sessions_count: number;
  latest_session_id: string | null;
  lead_score: string | null;
  next_step: string | null;
  brief_at: string | null;
  crm_sync_status: string | null;
}

export interface LeadFilter {
  score?: string;
  from?: string;
  to?: string;
  q?: string;
}

/** GET /v1/settings/tenant (admin+). */
export interface TenantSettings {
  name: string;
  slug: string;
  plan: string;
  region: string;
  monthly_minutes_allowance: number;
  hard_stop_at_allowance: boolean;
  data_retention_days: number;
  recording_enabled: boolean;
  meeting_recording_enabled: boolean;
  allowed_widget_origins: string[];
  widget_key: string | null;
  updated_at: string;
}

/** Body of PUT /v1/settings/tenant. */
export interface TenantSettingsRequest {
  name: string;
  allowed_widget_origins: string[];
  recording_enabled: boolean;
  meeting_recording_enabled: boolean;
}
