import { describe, expect, it, vi } from 'vitest';

import { formatTimer, initialState, isLive, isOpen } from '../src/app/state.ts';
import { VISITOR_KEY, visitorId } from '../src/app/storage.ts';
import { Emitter, isWidgetEvent } from '../src/shared/events.ts';

describe('visitorId', () => {
  it('stores a new id under da_vid and reuses it', () => {
    const store = new Map<string, string>();
    const storage = { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => void store.set(k, v) };
    const id = visitorId(storage);
    expect(store.get(VISITOR_KEY)).toBe(id);
    expect(visitorId(storage)).toBe(id);
  });

  it('falls back to a stable in-memory id when storage is blocked', () => {
    const blocked = { getItem: () => { throw new Error('blocked'); }, setItem: () => undefined };
    const first = visitorId(blocked);
    expect(visitorId(null)).toBe(first);
  });

  it('uses window.localStorage by default', () => {
    localStorage.clear();
    const id = visitorId();
    expect(localStorage.getItem(VISITOR_KEY)).toBe(id);
  });
});

describe('Emitter', () => {
  it('calls listeners with frozen details and supports unsubscribe', () => {
    const emitter = new Emitter();
    const listener = vi.fn();
    const off = emitter.on('opened', listener);
    emitter.emit('opened', { a: 1 });
    off();
    emitter.emit('opened', {});
    expect(listener).toHaveBeenCalledTimes(1);
    expect(Object.isFrozen(listener.mock.calls[0]?.[0])).toBe(true);
  });

  it('isolates throwing listeners', () => {
    const queued = vi.spyOn(globalThis, 'queueMicrotask').mockImplementation(() => undefined);
    const emitter = new Emitter();
    const good = vi.fn();
    emitter.on('error', () => { throw new Error('host bug'); });
    emitter.on('error', good);
    emitter.emit('error', {});
    expect(good).toHaveBeenCalled();
    expect(queued).toHaveBeenCalled();
    queued.mockRestore();
  });

  it('knows the event names', () => {
    expect(isWidgetEvent('session_started')).toBe(true);
    expect(isWidgetEvent('nope')).toBe(false);
  });
});

describe('state helpers', () => {
  it('formats the timer as mm:ss of max', () => {
    expect(formatTimer(75, 30)).toBe('01:15 / 30:00');
    expect(formatTimer(-3, 5)).toBe('00:00 / 05:00');
  });

  it('classifies phases', () => {
    expect(isLive('paused_no_mic')).toBe(true);
    expect(isLive('ended')).toBe(false);
    expect(isOpen('idle')).toBe(false);
    expect(initialState('en', '').phase).toBe('idle');
  });
});
