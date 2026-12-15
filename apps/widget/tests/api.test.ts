import { describe, expect, it, vi } from 'vitest';

import { ApiError, httpSessionApi, pageUrlFor, parseSession, requestBody, utmFrom } from '../src/app/api.ts';
import { APP, config, KEY } from './helpers.ts';

const okBody = {
  session_id: 's-1', livekit_url: 'wss://lk.example.test', token: 't',
  persona: { name: 'Ava', avatar_url: 'https://cdn.example.test/ava.png', languages: ['en', 7] }, max_minutes: 20,
};

function response(status: number, body: unknown, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), { status, headers });
}

describe('requestBody', () => {
  it('builds the widget request of 03-api.md 4.1', () => {
    const body = requestBody(config(), {
      language: 'hi', prefill: { name: 'Priya', email: 'p@acme.test' },
      pageUrl: 'https://acme.test/pricing?utm_source=google&email=p@acme.test#x',
    });
    expect(body).toEqual({
      app_id: APP, channel: 'widget', link_token: null, visitor: { name: 'Priya', email: 'p@acme.test', company: null },
      language: 'hi', page_url: 'https://acme.test/pricing', utm: { source: 'google' },
    });
  });

  it('builds the link request without visitor or language', () => {
    const body = requestBody(config({ key: '', app: '', linkToken: 'link-token-123' }), {
      language: 'auto', prefill: {}, pageUrl: 'about:blank',
    });
    expect(body).toMatchObject({ app_id: null, channel: 'link', link_token: 'link-token-123', visitor: null, language: null, page_url: null, utm: null });
  });

  it('utm and page url helpers ignore bad input', () => {
    expect(utmFrom('nope')).toBeNull();
    expect(utmFrom('https://a.test/?utm_medium=cpc&utm_campaign=x')).toEqual({ medium: 'cpc', campaign: 'x' });
    expect(pageUrlFor('nope')).toBeNull();
  });
});

describe('parseSession', () => {
  it('maps and cleans the 201 body', () => {
    expect(parseSession(okBody)).toEqual({
      sessionId: 's-1', livekitUrl: 'wss://lk.example.test', token: 't', maxMinutes: 20,
      persona: { name: 'Ava', avatarUrl: 'https://cdn.example.test/ava.png', languages: ['en'] },
    });
    expect(parseSession({ ...okBody, persona: null, max_minutes: -1 })).toMatchObject({
      persona: { name: 'Demo assistant', avatarUrl: '', languages: [] }, maxMinutes: 30,
    });
  });

  it('rejects a body without token or with a non-websocket url', () => {
    expect(() => parseSession({ ...okBody, token: '' })).toThrow(ApiError);
    expect(() => parseSession({ ...okBody, livekit_url: 'https://x' })).toThrow(ApiError);
    expect(() => parseSession('x')).toThrow(ApiError);
  });
});

describe('httpSessionApi', () => {
  const request = { language: 'en', prefill: {}, pageUrl: 'https://acme.test/' };

  it('posts with the widget key, no cookies', async () => {
    const fetchFn = vi.fn(async () => response(201, okBody));
    const session = await httpSessionApi(config(), fetchFn)(request, new AbortController().signal);
    expect(session.sessionId).toBe('s-1');
    const [url, init] = fetchFn.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe('https://cdn.example.test/v1/sessions');
    expect(init).toMatchObject({ method: 'POST', credentials: 'omit', headers: { 'X-Widget-Key': KEY } });
  });

  it('sends no widget key on the link channel', async () => {
    const fetchFn = vi.fn(async () => response(201, okBody));
    await httpSessionApi(config({ linkToken: 'link-token-123' }), fetchFn)(request, new AbortController().signal);
    const [, init] = fetchFn.mock.calls[0] as unknown as [string, RequestInit];
    expect(init.headers).not.toHaveProperty('X-Widget-Key');
  });

  it.each([
    [503, 'no_capacity'], [429, 'rate_limited'], [500, 'unavailable'], [403, 'rejected'],
  ] as const)('maps HTTP %i to %s', async (status, kind) => {
    const fetchFn = vi.fn(async () => response(status, {}, { 'Retry-After': '5' }));
    const error = await httpSessionApi(config(), fetchFn)(request, new AbortController().signal).catch((e: unknown) => e);
    expect(error).toMatchObject({ kind, status, retryAfterS: 5 });
  });

  it('maps network failures, but rethrows aborts', async () => {
    const failing = vi.fn(async () => { throw new TypeError('offline'); });
    await expect(httpSessionApi(config(), failing)(request, new AbortController().signal)).rejects.toMatchObject({ kind: 'network' });
    const abort = new AbortController();
    abort.abort();
    await expect(httpSessionApi(config(), failing)(request, abort.signal)).rejects.toBeInstanceOf(TypeError);
  });

  it('treats an unreadable body as unavailable', async () => {
    const fetchFn = vi.fn(async () => new Response('not json', { status: 201 }));
    await expect(httpSessionApi(config(), fetchFn)(request, new AbortController().signal)).rejects.toMatchObject({ kind: 'unavailable' });
  });
});
