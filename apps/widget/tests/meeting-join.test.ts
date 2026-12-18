import { afterEach, describe, expect, it, vi } from 'vitest';

import { mount } from '../src/app/index.ts';
import { isMeetingUrl, meetingJoinForm, requestJoin } from '../src/app/meeting-join.ts';
import { config, FakeTransport, fakeTrack, flush, KEY, SESSION } from './helpers.ts';

const MEETING = 'https://acme.zoom.us/j/123?pwd=secret';

function respond(status: number): ReturnType<typeof vi.fn> {
  return vi.fn(async () => new Response(status === 201 ? '{}' : '', { status }));
}

describe('meeting join', () => {
  it('accepts only Zoom, Teams and Meet https links', () => {
    expect(isMeetingUrl(MEETING)).toBe(true);
    expect(isMeetingUrl(' https://teams.microsoft.com/l/meetup-join/x ')).toBe(true);
    expect(isMeetingUrl('https://meet.google.com/abc-defg-hij')).toBe(true);
    expect(isMeetingUrl('http://zoom.us/j/1')).toBe(false);
    expect(isMeetingUrl('https://zoom.us.evil.test/j/1')).toBe(false);
    expect(isMeetingUrl('nonsense')).toBe(false);
  });

  it('posts the link with the widget key and visitor id, without cookies', async () => {
    const fetchFn = respond(201);
    expect(await requestJoin(config(), MEETING, fetchFn as unknown as typeof fetch)).toBe('sent');
    const [url, init] = fetchFn.mock.calls[0] as [string, RequestInit];
    expect(url).toBe('https://cdn.example.test/v1/meetings/bots');
    expect(init.credentials).toBe('omit');
    expect((init.headers as Record<string, string>)['X-Widget-Key']).toBe(KEY);
    const body = JSON.parse(String(init.body)) as Record<string, string>;
    expect(body['meeting_url']).toBe(MEETING);
    expect(body['visitor_id']).toMatch(/^[A-Za-z0-9-]{8,64}$/);
  });

  it('maps server answers and never calls the API for other links', async () => {
    const fetchFn = respond(500);
    expect(await requestJoin(config(), 'https://evil.test/x', fetchFn as unknown as typeof fetch)).toBe('invalid');
    expect(fetchFn).not.toHaveBeenCalled();
    expect(await requestJoin(config(), MEETING, respond(429) as unknown as typeof fetch)).toBe('limit');
    expect(await requestJoin(config(), MEETING, respond(400) as unknown as typeof fetch)).toBe('invalid');
    expect(await requestJoin(config(), MEETING, fetchFn as unknown as typeof fetch)).toBe('failed');
    const offline = vi.fn(async () => {
      throw new TypeError('offline');
    });
    expect(await requestJoin(config(), MEETING, offline as unknown as typeof fetch)).toBe('failed');
  });

  it('the form shows the result and stops after a join', async () => {
    const panel = meetingJoinForm(config(), respond(201) as unknown as typeof fetch);
    document.body.append(panel);
    const input = panel.querySelector('input');
    const form = panel.querySelector('form');
    if (!input || !form) throw new Error('no form');
    input.value = MEETING;
    form.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush();
    expect(panel.textContent).toContain('on its way');
    expect(panel.querySelector('button')?.disabled).toBe(true);
    panel.remove();
  });

  it('the form lets the buyer fix an invalid link', async () => {
    const panel = meetingJoinForm(config(), respond(201) as unknown as typeof fetch);
    const input = panel.querySelector('input');
    const form = panel.querySelector('form');
    if (!input || !form) throw new Error('no form');
    input.value = 'https://evil.test';
    form.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush();
    expect(panel.textContent).toContain('Zoom, Microsoft Teams or Google Meet');
    expect(panel.querySelector('button')?.disabled).toBe(false);
  });

  it('is offered in the intro only when enabled and not for share links', async () => {
    const mountWith = (data: Record<string, string>): ShadowRoot => {
      const host = document.createElement('div');
      document.body.append(host);
      const root = host.attachShadow({ mode: 'open' });
      const app = mount(
        { root, config: config(data), emit: () => undefined, restoreFocus: () => undefined },
        { api: async () => SESSION, createTransport: async () => new FakeTransport(), getMic: async () => fakeTrack() },
      );
      app.open();
      return root;
    };
    const find = (root: ShadowRoot): HTMLButtonElement | undefined =>
      [...root.querySelectorAll('button')].find((b) => b.textContent === 'Join my meeting instead');

    expect(find(mountWith({}))).toBeUndefined();
    expect(find(mountWith({ meetingJoin: 'true', linkToken: 'AbCdEfGhIjKl' }))).toBeUndefined();
    const root = mountWith({ meetingJoin: 'true' });
    find(root)?.click();
    await vi.waitFor(() => expect(root.querySelector('input[type="url"]')).not.toBeNull());
  });
});
