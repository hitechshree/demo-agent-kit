import openapi from '../../../../../../packages/contracts/schemas/api/openapi.json';
import {
  AppRequest,
  CredentialsRequest,
  ForbiddenRuleRequest,
  KnowledgeSourceRequest,
  LinkPrefill,
  LinkRequest,
  MapRequest,
  PersonaRequest,
  SessionSummary,
} from './api.models';

/**
 * Contract drift guard: the hand-written request and summary types must have exactly the properties the committed
 * OpenAPI document declares. A full object literal of each type is the type's key list (TypeScript rejects missing
 * or extra keys), and the spec compares it with openapi.json.
 */
const schemas = openapi.components.schemas as Record<string, { properties?: Record<string, unknown> }>;

function contractKeys(name: string): string[] {
  return Object.keys(schemas[name]?.properties ?? {}).sort();
}

const samples: Record<string, object> = {
  AppRequest: {
    name: '', base_url: '', url_allowlist: [], login_method: '', reset_method: null, reset_hook_url: null,
    zoom_percent: null, viewport_width: null, viewport_height: null, login_url_globs: null, home_marker: null,
  } satisfies AppRequest,
  MapRequest: { notes: null, pages: [], features: [] } satisfies MapRequest,
  PersonaRequest: {
    name: '', display_title: '', avatar_ref: null, voice: {}, languages: null, default_language: null, tone: null,
    qualification_fields: [], greeting: null, disclosure_text: null, booking_link: null, max_minutes: null,
    booking_provider: null, meeting_slides: null,
  } satisfies PersonaRequest,
  KnowledgeSourceRequest: {
    app_id: null, type: '', uri: '', title: null, include_globs: null, exclude_globs: null, max_pages: null,
  } satisfies KnowledgeSourceRequest,
  SessionSummary: {
    id: '', app_id: '', channel: '', status: '', language: '', requested_at: '', started_at: null, ended_at: null,
    end_reason: null, duration_s: null, lead_score: null, visitor: null,
  } satisfies SessionSummary,
  CredentialsRequest: { username: '', password: '', totp_secret: null } satisfies CredentialsRequest,
  ForbiddenRuleRequest: { kind: 'element', pattern: {}, reason: '', enabled: null } satisfies ForbiddenRuleRequest,
  LinkRequest: { app_id: '', prefill: null, expires_in_days: null, max_uses: null } satisfies LinkRequest,
  LinkPrefill: { name: null, email: null, company: null, role: null, reason_contacted: null } satisfies LinkPrefill,
};

describe('api.models vs openapi.json', () => {
  for (const [name, sample] of Object.entries(samples)) {
    it(`${name} matches the contract`, () => {
      expect(Object.keys(sample).sort()).toEqual(contractKeys(name));
    });
  }
});
