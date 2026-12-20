// "Join my meeting instead" (ADR 0034): the buyer pastes a Zoom, Teams or Meet link and the agent joins that call.
// Lazy chunk: only loaded when the buyer asks for it. One join per visitor per day (the server enforces it).
import type { WidgetConfig } from '../shared/config.ts';
import { h } from './dom.ts';
import { visitorId } from './storage.ts';

export type JoinResult = 'sent' | 'invalid' | 'limit' | 'failed';

const MESSAGES: Record<JoinResult, string> = {
  sent: 'The demo agent is on its way. Admit it from the waiting room.',
  invalid: 'Please paste a Zoom, Microsoft Teams or Google Meet link.',
  limit: 'The agent already joined a meeting for you today. Please try again tomorrow.',
  failed: 'The agent could not be sent right now. Please try again later.',
};

/** Same hosts the server accepts (MeetingPlatforms); the server checks again. */
export function isMeetingUrl(value: string): boolean {
  try {
    const url = new URL(value.trim());
    const host = url.hostname.toLowerCase();
    return (
      url.protocol === 'https:' &&
      (host === 'zoom.us' || host.endsWith('.zoom.us') || host === 'teams.microsoft.com' || host === 'teams.live.com' ||
        host === 'meet.google.com')
    );
  } catch {
    return false;
  }
}

/** POST /v1/meetings/bots with the widget key; no cookies. */
export async function requestJoin(config: WidgetConfig, meetingUrl: string, fetchFn: typeof fetch = fetch): Promise<JoinResult> {
  if (!isMeetingUrl(meetingUrl)) return 'invalid';
  try {
    const response = await fetchFn(`${config.apiBase}/v1/meetings/bots`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Widget-Key': config.key },
      body: JSON.stringify({ meeting_url: meetingUrl.trim(), app_id: config.appId, visitor_id: visitorId() }),
      credentials: 'omit',
      mode: 'cors',
    });
    if (response.status === 201) return 'sent';
    if (response.status === 429) return 'limit';
    return response.status === 400 ? 'invalid' : 'failed';
  } catch {
    return 'failed';
  }
}

export function meetingJoinForm(config: WidgetConfig, fetchFn: typeof fetch = fetch): HTMLElement {
  const input = h('input', { type: 'url', 'aria-label': 'Meeting link', placeholder: 'https://zoom.us/j/...', 'data-autofocus': true });
  const send = h('button', { type: 'submit' }, 'Send agent');
  const status = h('p', { class: 'note', role: 'status', 'aria-live': 'polite' });
  const form = h('form', {}, input, send);
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    send.disabled = true;
    void requestJoin(config, input.value, fetchFn).then((result) => {
      status.textContent = MESSAGES[result];
      send.disabled = result === 'sent' || result === 'limit';
    });
  });
  queueMicrotask(() => input.focus());
  return h('div', {}, form, status);
}
