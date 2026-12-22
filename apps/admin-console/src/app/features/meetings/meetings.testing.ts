import { Persona, TargetApp } from '../../core/api/api.models';
import { CalendarConnection, EntrySettings, MeetingBot } from './meetings.models';

export function bot(overrides: Partial<MeetingBot> = {}): MeetingBot {
  return {
    meeting_bot_id: 'b1',
    session_id: 's1',
    platform: 'zoom',
    status: 'in_call',
    bot_name: 'Ava',
    scheduled_join_at: null,
    status_changed_at: '2026-12-16T10:00:00Z',
    admitted_at: '2026-12-16T10:00:00Z',
    left_at: null,
    leave_reason: null,
    recording: false,
    created_at: '2026-12-16T09:59:00Z',
    source: 'api',
    title: null,
    ...overrides,
  };
}

export function app(overrides: Partial<TargetApp> = {}): TargetApp {
  return {
    id: 'a1',
    name: 'Fixture App',
    base_url: 'http://fixture-app:4000',
    url_allowlist: [],
    login_method: 'form',
    reset_method: 'none',
    reset_hook_url: null,
    zoom_percent: 100,
    viewport_width: 1280,
    viewport_height: 800,
    status: 'active',
    has_credentials: true,
    created_at: '2026-12-01T00:00:00Z',
    updated_at: '2026-12-01T00:00:00Z',
    ...overrides,
  };
}

export function persona(overrides: Partial<Persona> = {}): Persona {
  return {
    id: 'p1',
    name: 'Ava',
    display_title: 'Demo guide',
    avatar_ref: null,
    voice: {},
    languages: ['en'],
    default_language: 'en',
    tone: 'friendly',
    qualification_fields: [],
    greeting: null,
    disclosure_text: {},
    booking_link: null,
    max_minutes: 30,
    created_at: '2026-12-01T00:00:00Z',
    ...overrides,
  };
}

export function connection(overrides: Partial<CalendarConnection> = {}): CalendarConnection {
  return {
    id: 'c1',
    user_id: 'u1',
    provider: 'google',
    auto_join_rule: 'invited_agent_address',
    app_id: null,
    status: 'active',
    last_synced_at: null,
    last_error: null,
    created_at: '2026-12-01T00:00:00Z',
    mine: true,
    ...overrides,
  };
}

export function settings(overrides: Partial<EntrySettings> = {}): EntrySettings {
  return {
    agent_address: 'demo@internal.agents.test',
    agent_address_custom: null,
    agent_address_default: 'demo@internal.agents.test',
    slack_team_id: null,
    slack_default_app_id: null,
    slack_timezone: 'UTC',
    slack_enabled: true,
    calendar_providers: { google: true, outlook: false },
    ...overrides,
  };
}

export function buttonWith(el: HTMLElement, text: string): HTMLButtonElement {
  const b = [...el.querySelectorAll('button')].find((x) => x.textContent.trim() === text);
  if (!b) throw new Error(`no button ${text}`);
  return b;
}

export function typeInto(el: HTMLElement, selector: string, value: string): void {
  const input = el.querySelector<HTMLInputElement | HTMLTextAreaElement>(selector);
  if (!input) throw new Error(`no ${selector}`);
  input.value = value;
  input.dispatchEvent(new Event('input'));
}
