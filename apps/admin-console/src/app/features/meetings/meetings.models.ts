/** Wire shapes of the Meetings service (ADR 0024, ADR 0034). Hand-written: Meetings is not in openapi.json yet. */

export type MeetingPlatform = 'zoom' | 'teams' | 'meet';
export type BotSource = 'api' | 'slack' | 'calendar' | 'widget';

export interface MeetingBot {
  meeting_bot_id: string;
  session_id: string;
  platform: MeetingPlatform;
  status: string;
  bot_name: string;
  scheduled_join_at: string | null;
  status_changed_at: string;
  admitted_at: string | null;
  left_at: string | null;
  leave_reason: string | null;
  recording: boolean;
  created_at: string;
  source: BotSource;
  title: string | null;
}

export interface BotList {
  items: MeetingBot[];
}

export interface CreateBotRequest {
  meeting_url: string;
  app_id: string;
  persona_id: string | null;
  join_at: string | null;
  buyer_context: { company?: string; notes?: string } | null;
  recording: boolean;
}

export interface CreateBotResponse {
  meeting_bot_id: string;
  session_id: string;
  status: string;
}

export type AutoJoinRule = 'invited_agent_address' | 'external_attendees' | 'manual';
export type CalendarProvider = 'google' | 'outlook';

export interface CalendarConnection {
  id: string;
  user_id: string;
  provider: CalendarProvider;
  auto_join_rule: AutoJoinRule;
  app_id: string | null;
  status: 'active' | 'error' | 'revoked';
  last_synced_at: string | null;
  last_error: string | null;
  created_at: string;
  mine: boolean;
}

export interface CalendarSyncResult {
  events: number;
  scheduled: number;
  cancelled: number;
  status: string;
}

export interface EntrySettings {
  agent_address: string | null;
  agent_address_custom: string | null;
  agent_address_default: string | null;
  slack_team_id: string | null;
  slack_default_app_id: string | null;
  slack_timezone: string;
  slack_enabled: boolean;
  calendar_providers: Record<string, boolean>;
}

export interface EntrySettingsRequest {
  agent_address: string | null;
  slack_team_id: string | null;
  slack_default_app_id: string | null;
  slack_timezone: string | null;
}

/** Bots that can still be told to leave (or cancelled when scheduled). */
export const ACTIVE_STATUSES: readonly string[] = ['scheduled', 'joining', 'waiting_room', 'in_call'];

export const PLATFORM_LABELS: Record<MeetingPlatform, string> = { zoom: 'Zoom', teams: 'Teams', meet: 'Meet' };

const STATUS_LABELS: Record<string, string> = {
  scheduled: 'Scheduled',
  joining: 'Joining',
  waiting_room: 'Waiting room',
  in_call: 'In call',
  left: 'Left',
  failed: 'Failed',
};

/** Chip text for a bot status (06-frontend.md 3.2); unknown statuses are shown as sent. */
export function statusLabel(status: string): string {
  return STATUS_LABELS[status] ?? status;
}

export const RULE_LABELS: Record<AutoJoinRule, string> = {
  invited_agent_address: 'When the agent address is invited',
  external_attendees: 'Meetings with external attendees',
  manual: 'Never (manual)',
};

/** Same hosts the Meetings service accepts (MeetingPlatforms): a quick check before the server validates. */
export function detectPlatform(url: string): MeetingPlatform | null {
  let parsed: URL;
  try {
    parsed = new URL(url.trim());
  } catch {
    return null;
  }
  if (parsed.protocol !== 'https:') return null;
  const host = parsed.hostname.toLowerCase();
  if (host === 'zoom.us' || host.endsWith('.zoom.us')) return 'zoom';
  if (host === 'teams.microsoft.com' || host === 'teams.live.com') return 'teams';
  if (host === 'meet.google.com') return 'meet';
  return null;
}

/** A datetime-local value ("2026-12-16T14:30") read in the browser's zone, as an ISO instant; null when empty. */
export function localToIso(value: string): string | null {
  if (value.trim() === '') return null;
  const at = new Date(value);
  return Number.isNaN(at.getTime()) ? null : at.toISOString();
}
