import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { ApiError, type SessionApi } from '../src/app/api.ts';
import {
  CONNECT_TIMEOUT_MS,
  HUMAN_REQUEST,
  RECONNECT_GIVE_UP_MS,
  RECONNECT_NOTICE_MS,
  WidgetController,
  type ControllerDeps,
} from '../src/app/controller.ts';
import { config, FakeTransport, fakeTrack, flush, SESSION } from './helpers.ts';

interface Harness {
  readonly controller: WidgetController;
  readonly transport: FakeTransport;
  readonly emitted: [string, Readonly<Record<string, unknown>>][];
  readonly api: ReturnType<typeof vi.fn>;
  readonly getMic: ReturnType<typeof vi.fn>;
}

function harness(overrides: Partial<ControllerDeps> = {}, transport = new FakeTransport()): Harness {
  const emitted: [string, Readonly<Record<string, unknown>>][] = [];
  const api = vi.fn<SessionApi>(async () => SESSION);
  const getMic = vi.fn(async () => fakeTrack());
  const controller = new WidgetController({
    config: config({ bookingUrl: 'https://book.example.test/fallback' }),
    api,
    createTransport: async () => transport,
    getMic,
    emit: (event, detail) => emitted.push([event, detail]),
    visitorId: () => 'visitor-1',
    pageUrl: () => 'https://acme.test/pricing',
    onChange: () => undefined,
    ...overrides,
  });
  return { controller, transport, emitted, api, getMic };
}

async function live(h: Harness, mode: 'voice' | 'chat' = 'voice'): Promise<void> {
  h.controller.open();
  await h.controller.start(mode);
  await flush();
}

const events = (h: Harness): string[] => h.emitted.map(([name]) => name);

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('start', () => {
  it('opens to intro, then goes live with the mic and announces the session', async () => {
    const h = harness();
    h.controller.open({ name: 'Priya' });
    expect(h.controller.current.phase).toBe('intro');
    await h.controller.start('voice');
    expect(h.controller.current).toMatchObject({ phase: 'live', micOn: true, sessionId: 's-1', persona: SESSION.persona });
    expect(h.api.mock.calls[0]?.[0]).toMatchObject({ prefill: { name: 'Priya' }, pageUrl: 'https://acme.test/pricing' });
    expect(events(h)).toEqual(['opened', 'session_started']);
    expect(h.transport.published).toHaveLength(1);
    const telemetry = h.transport.sent.filter((m) => m.topic === 'telemetry').map((m) => JSON.parse(m.text) as { type: string });
    expect(telemetry.map((t) => t.type)).toEqual(['hello', 'visibility', 'mic']);
  });

  it('chat mode never asks for the microphone', async () => {
    const h = harness();
    await live(h, 'chat');
    expect(h.getMic).not.toHaveBeenCalled();
    expect(h.controller.current).toMatchObject({ phase: 'live', micOn: false });
  });

  it('a denied microphone gives paused_no_mic and reports it', async () => {
    const h = harness({ getMic: async () => { throw new DOMException('denied', 'NotAllowedError'); } });
    await live(h);
    expect(h.controller.current.phase).toBe('paused_no_mic');
    expect(h.transport.sent.some((m) => m.text.includes('"blocked":true'))).toBe(true);
  });

  it('a failed mic publish also falls back to typing', async () => {
    const transport = new FakeTransport();
    transport.failPublish = true;
    const h = harness({}, transport);
    await live(h);
    expect(h.controller.current.phase).toBe('paused_no_mic');
  });

  it('ignores a second start while connecting', async () => {
    const h = harness();
    h.controller.open();
    const first = h.controller.start('chat');
    await h.controller.start('chat');
    await first;
    expect(h.api).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['no_capacity', 'busy'],
    ['rate_limited', 'Too many'],
    ['rejected', 'not available'],
    ['network', 'Something went wrong'],
  ] as const)('shows a friendly error for %s', async (kind, text) => {
    const h = harness({ api: async () => { throw new ApiError(kind, 0, 0); } });
    await live(h);
    expect(h.controller.current.phase).toBe('error');
    expect(h.controller.current.errorMessage).toContain(text);
    expect(h.emitted.at(-1)).toEqual(['error', { code: kind }]);
  });

  it('times out after 10 s and stops the microphone it got', async () => {
    const track = fakeTrack();
    const h = harness({ api: (_r, signal) => new Promise((_resolve, reject) => signal.addEventListener('abort', () => reject(new Error('aborted')))), getMic: async () => track });
    h.controller.open();
    const started = h.controller.start('voice');
    await vi.advanceTimersByTimeAsync(CONNECT_TIMEOUT_MS);
    await started;
    expect(h.controller.current.phase).toBe('error');
    expect(h.controller.current.errorMessage).toContain('too long');
    expect(track.stop).toHaveBeenCalled();
  });

  it('closing while the session request is in flight stops the microphone once start resolves', async () => {
    const track = fakeTrack();
    let resolveMic: (t: MediaStreamTrack) => void = () => undefined;
    let resolveApi: () => void = () => undefined;
    const h = harness({
      // The API ignores the abort signal, so start continues past the request after close.
      api: () => new Promise((resolve) => { resolveApi = () => resolve(SESSION); }),
      getMic: () => new Promise((resolve) => { resolveMic = resolve; }),
    });
    h.controller.open();
    const started = h.controller.start('voice');
    await flush();
    h.controller.close();
    resolveApi();
    await flush();
    expect(track.stop).not.toHaveBeenCalled();
    resolveMic(track);
    await started;
    expect(track.stop).toHaveBeenCalledTimes(1);
    expect(h.controller.current.phase).toBe('idle');
    expect(h.transport.published).toEqual([]);
  });

  it('closing while the session request is in flight stops the microphone when start fails', async () => {
    const track = fakeTrack();
    const h = harness({
      api: (_r, signal) => new Promise((_resolve, reject) => signal.addEventListener('abort', () => reject(new Error('aborted')))),
      getMic: async () => track,
    });
    h.controller.open();
    const started = h.controller.start('voice');
    await flush();
    h.controller.close();
    await started;
    expect(track.stop).toHaveBeenCalledTimes(1);
    expect(h.controller.current.phase).toBe('idle');
  });

  it('a room that connects after the timeout is left again', async () => {
    const transport = new FakeTransport();
    let release: () => void = () => undefined;
    transport.connectGate = new Promise((resolve) => { release = resolve; });
    const h = harness({}, transport);
    h.controller.open();
    const started = h.controller.start('chat');
    await vi.advanceTimersByTimeAsync(CONNECT_TIMEOUT_MS);
    release();
    await started;
    expect(transport.disconnected).toBe(true);
    expect(h.controller.current.phase).toBe('error');
  });

  it('retry starts again in the same mode', async () => {
    let calls = 0;
    const h = harness({ api: async () => { calls += 1; if (calls === 1) throw new ApiError('no_capacity', 503, 5); return SESSION; } });
    await live(h, 'chat');
    h.controller.retry();
    await flush();
    expect(h.controller.current).toMatchObject({ phase: 'live', mode: 'chat' });
  });
});

describe('live session', () => {
  it('shows product video, agent audio, speaking ring and captions', async () => {
    const h = harness();
    await live(h);
    const track = fakeTrack();
    h.transport.emit({ type: 'video', track });
    h.transport.emit({ type: 'audio', track });
    h.transport.emit({ type: 'speaking', speaking: true });
    h.transport.emit({ type: 'caption', caption: { speaker: 'agent', text: 'From the stream', final: true, id: 'x' } });
    h.transport.data('captions', { speaker: 'agent', text: 'Hello', final: true });
    h.transport.data('captions', '');
    h.transport.data('chat', { text: 'Chat reply' });
    h.transport.data('chat', '');
    h.transport.data('unknown', 'ignored');
    expect(h.controller.current).toMatchObject({ videoTrack: track, audioTrack: track, agentSpeaking: true });
    expect(h.controller.current.captions.map((c) => c.text)).toEqual(['From the stream', 'Hello', 'Chat reply']);
  });

  it('sends chat as plain text and shows it, ignoring empty input', async () => {
    const h = harness();
    await live(h, 'chat');
    await h.controller.sendChat('  How much?  ');
    await h.controller.sendChat('   ');
    await h.controller.talkToHuman();
    const chats = h.transport.sent.filter((m) => m.topic === 'chat').map((m) => m.text);
    expect(chats).toEqual(['How much?', HUMAN_REQUEST]);
    expect(h.controller.current.captions.at(-1)).toMatchObject({ speaker: 'you', text: HUMAN_REQUEST });
  });

  it('toggles the mic and reports it', async () => {
    const h = harness();
    await live(h);
    await h.controller.toggleMic();
    expect(h.controller.current.micOn).toBe(false);
    expect(h.transport.micEnabled).toBe(false);
    await h.controller.toggleMic();
    expect(h.controller.current.micOn).toBe(true);
  });

  it('the mic button asks again in chat mode or after a denial', async () => {
    const h = harness();
    await live(h, 'chat');
    await h.controller.toggleMic();
    expect(h.controller.current).toMatchObject({ phase: 'live', micOn: true });
    expect(h.getMic).toHaveBeenCalledTimes(1);
  });

  it('handles agent ui messages', async () => {
    const h = harness();
    await live(h);
    h.transport.data('ui', { type: 'show_booking', url: 'https://cal.example.test/x' });
    h.transport.data('ui', { type: 'lead_form' });
    h.transport.data('ui', { type: 'recording', active: true });
    h.transport.data('ui', { type: 'lead_captured' });
    h.transport.data('ui', { type: 'booking_made' });
    h.transport.data('ui', 'garbage');
    expect(h.controller.current).toMatchObject({ bookingUrl: 'https://cal.example.test/x', leadForm: true, recording: true });
    expect(events(h).slice(-2)).toEqual(['lead_captured', 'booking_made']);
    h.transport.data('ui', { type: 'end', summary: 'We saw reports.' });
    expect(h.controller.current).toMatchObject({ phase: 'ended', summary: 'We saw reports.' });
    expect(h.emitted.at(-1)).toEqual(['session_ended', { session_id: 's-1', reason: 'agent_ended' }]);
  });

  it('lead form sends telemetry and emits lead_captured without personal data', async () => {
    const h = harness();
    await live(h);
    h.transport.data('ui', { type: 'lead_form' });
    h.controller.submitLead({ name: 'Priya', email: 'p@acme.test', company: 'Acme' });
    expect(h.controller.current.leadForm).toBe(false);
    expect(h.transport.sent.at(-1)?.text).toContain('"type":"lead"');
    expect(h.emitted.at(-1)).toEqual(['lead_captured', { session_id: 's-1' }]);
    h.transport.data('ui', { type: 'lead_form' });
    h.controller.dismissLeadForm();
    expect(h.controller.current.leadForm).toBe(false);
  });

  it('reports visibility and language changes while live', async () => {
    const h = harness();
    h.controller.setVisible(false); // not live yet: nothing sent
    await live(h);
    h.controller.setVisible(false);
    h.controller.setLanguage('hi');
    await flush();
    const types = h.transport.sent.map((m) => m.text);
    expect(types).toContain(JSON.stringify({ type: 'visibility', visible: false }));
    expect(types).toContain(JSON.stringify({ type: 'language', language: 'hi' }));
    expect(h.controller.current.language).toBe('hi');
  });

  it('counts elapsed seconds', async () => {
    const h = harness();
    await live(h);
    await vi.advanceTimersByTimeAsync(3000);
    expect(h.controller.current.elapsedS).toBe(3);
  });

  it('booking button is reported', async () => {
    const h = harness();
    await live(h);
    h.controller.bookingOpened();
    expect(h.emitted.at(-1)).toEqual(['booking_made', { session_id: 's-1', source: 'button' }]);
  });
});

describe('reconnect and end', () => {
  it('shows Reconnecting after 1 s and clears it on reconnect', async () => {
    const h = harness();
    await live(h);
    h.transport.emit({ type: 'connection', state: 'reconnecting' });
    h.transport.emit({ type: 'connection', state: 'reconnecting' });
    await vi.advanceTimersByTimeAsync(RECONNECT_NOTICE_MS - 10);
    expect(h.controller.current.reconnecting).toBe(false);
    await vi.advanceTimersByTimeAsync(20);
    expect(h.controller.current.reconnecting).toBe(true);
    h.transport.emit({ type: 'connection', state: 'reconnected' });
    expect(h.controller.current.reconnecting).toBe(false);
    await vi.advanceTimersByTimeAsync(RECONNECT_GIVE_UP_MS);
    expect(h.controller.current.phase).toBe('live');
  });

  it('ends after 30 s without the room', async () => {
    const h = harness();
    await live(h);
    h.transport.emit({ type: 'connection', state: 'reconnecting' });
    await vi.advanceTimersByTimeAsync(RECONNECT_GIVE_UP_MS);
    expect(h.controller.current.phase).toBe('ended');
    expect(h.transport.disconnected).toBe(true);
    expect(h.emitted.at(-1)).toEqual(['session_ended', { session_id: 's-1', reason: 'disconnected' }]);
  });

  it('ends when the room disconnects or the agent leaves', async () => {
    const a = harness();
    await live(a);
    a.transport.emit({ type: 'connection', state: 'disconnected' });
    expect(a.controller.current.phase).toBe('ended');
    const b = harness();
    await live(b);
    b.transport.emit({ type: 'agent_left' });
    expect(b.emitted.at(-1)?.[1]).toMatchObject({ reason: 'agent_left' });
  });

  it('end button stops the mic and leaves the room; late events are ignored', async () => {
    const track = fakeTrack();
    const h = harness({ getMic: async () => track });
    await live(h);
    const onEvent = h.transport.emit;
    h.controller.end();
    expect(track.stop).toHaveBeenCalled();
    expect(h.controller.current.phase).toBe('ended');
    onEvent({ type: 'speaking', speaking: true });
    expect(h.controller.current.agentSpeaking).toBe(false);
    h.controller.end(); // already ended: no second event
    expect(events(h).filter((e) => e === 'session_ended')).toHaveLength(1);
  });

  it('Esc/close while live asks first; confirming ends and closes', async () => {
    const h = harness();
    await live(h);
    h.controller.requestClose();
    expect(h.controller.current.confirmingEnd).toBe(true);
    h.controller.cancelClose();
    expect(h.controller.current.confirmingEnd).toBe(false);
    h.controller.requestClose();
    h.controller.close();
    expect(h.controller.current.phase).toBe('idle');
    expect(h.emitted.at(-1)).toEqual(['session_ended', { session_id: 's-1', reason: 'closed' }]);
  });

  it('closing the intro needs no confirmation; restart goes back to intro', async () => {
    const h = harness();
    h.controller.open();
    h.controller.requestClose();
    expect(h.controller.current.phase).toBe('idle');
    await live(h);
    h.controller.end();
    h.controller.restart();
    expect(h.controller.current).toMatchObject({ phase: 'intro', captions: [] });
  });

  it('ignores chat and mic while not live', async () => {
    const h = harness();
    await h.controller.sendChat('hi');
    await h.controller.toggleMic();
    expect(h.transport.sent).toEqual([]);
  });
});
