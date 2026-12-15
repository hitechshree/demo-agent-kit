import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import {
  READY_ATTEMPTS,
  READY_RETRY_MS,
  StageApp,
  type ProductTrack,
  type StageRoom,
  type StageRoomHandlers,
  type StageView,
} from '../src/app.ts';
import type { StageState } from '../src/state.ts';

const enc = (v: unknown): Uint8Array => new TextEncoder().encode(JSON.stringify(v));

class FakeRoom implements StageRoom {
  handlers: StageRoomHandlers | undefined;
  published: { topic: string; payload: unknown }[] = [];
  failures = 0;
  connectError = false;
  audioAllowed = true;
  audioCalls = 0;

  listen(handlers: StageRoomHandlers): void {
    this.handlers = handlers;
  }

  get h(): StageRoomHandlers {
    if (this.handlers === undefined) throw new Error('not listening');
    return this.handlers;
  }

  async connect(): Promise<void> {
    if (this.connectError) throw new Error('refused');
  }

  async startAudio(): Promise<boolean> {
    this.audioCalls += 1;
    return this.audioAllowed;
  }

  async publish(topic: string, payload: Uint8Array): Promise<void> {
    if (this.failures > 0) {
      this.failures -= 1;
      throw new Error('publish failed');
    }
    this.published.push({ topic, payload: JSON.parse(new TextDecoder().decode(payload)) });
  }
}

class FakeView implements StageView {
  states: StageState[] = [];
  frame: (() => boolean) | undefined;
  attached = 0;

  render(state: StageState): void {
    this.states.push(state);
  }

  showProduct(track: ProductTrack, onFrame: () => boolean): void {
    track.attach({} as HTMLVideoElement);
    this.frame = onFrame;
  }

  get last(): StageState {
    const state = this.states.at(-1);
    if (state === undefined) throw new Error('never rendered');
    return state;
  }
}

function setup(now = 840): { room: FakeRoom; view: FakeView; app: StageApp; sleeps: number[] } {
  const room = new FakeRoom();
  const view = new FakeView();
  const sleeps: number[] = [];
  const clock = { now: () => now, sleep: async (ms: number) => void sleeps.push(ms) };
  const app = new StageApp(room, view, { captions: true, pageOrigin: 'https://demo.example.test', clock });
  return { room, view, app, sleeps };
}

const flush = (): Promise<void> => new Promise((resolve) => setImmediate(resolve));

describe('StageApp', () => {
  it('renders, connects and posts stage_ready once on the first frame', async () => {
    const { room, view, app } = setup(1234.6);
    await app.start();
    assert.equal(view.states[0]?.status, 'Connecting...');
    assert.equal(view.last.status, 'Waiting for the product...');
    room.h.productVideo({ attach: () => void (view.attached += 1) });
    assert.equal(view.attached, 1);
    assert.equal(view.frame?.(), false); // publish in flight
    await flush();
    assert.equal(view.frame?.(), true);
    assert.equal(app.ready, true);
    assert.deepEqual(room.published, [{ topic: 'stage', payload: { type: 'stage_ready', first_frame_ms: 1235 } }]);
    assert.equal(view.last.status, '');
  });

  it('retries a failed publish, then waits for the next frame', async () => {
    const { room, view, app, sleeps } = setup();
    await app.start();
    room.h.productVideo({ attach: () => undefined });
    room.failures = READY_ATTEMPTS;
    view.frame?.();
    await flush();
    await flush();
    assert.equal(app.ready, false);
    assert.deepEqual(sleeps, Array(READY_ATTEMPTS - 1).fill(READY_RETRY_MS));
    assert.equal(view.last.status, 'Stage not ready');
    view.frame?.();
    await flush();
    assert.equal(app.ready, true);
    assert.equal(room.published.length, 1);
  });

  it('does not overwrite the ready status when the frame comes before connect resolves', async () => {
    const { room, view, app } = setup();
    room.connect = async () => {
      room.h.productVideo({ attach: () => undefined });
      view.frame?.();
      await flush();
    };
    await app.start();
    assert.equal(app.ready, true);
    assert.equal(view.last.status, '');
  });

  it('shows a short status when connecting fails or audio is blocked', async () => {
    const failing = setup();
    failing.room.connectError = true;
    await failing.app.start();
    assert.equal(failing.view.last.status, 'Stage could not connect');

    const blocked = setup();
    blocked.room.audioAllowed = false;
    await blocked.app.start();
    assert.equal(blocked.view.last.status, 'Audio blocked');
    blocked.room.h.audioBlocked();
    await flush();
    assert.equal(blocked.room.audioCalls, 2);
    blocked.room.h.disconnected();
    assert.equal(blocked.view.last.status, 'Disconnected');
  });

  it('applies stage commands, captions, speaking and the agent name', async () => {
    const { room, view, app } = setup();
    await app.start();
    room.h.agentName('Eva');
    room.h.data('stage', enc({ type: 'presence', state: 'paused' }), 'agent');
    room.h.data('stage', enc({ type: 'slide', deck_id: 'd', slide_index: 1, url: '/s/1.png' }), 'agent');
    room.h.data('stage', enc({ type: 'bogus' }), 'agent');
    room.h.data('chat', enc({ text: 'ignored' }), 'agent');
    room.h.speaking(true);
    room.h.data('captions', enc({ speaker: 'Eva', text: 'Hello', final: false }), 'agent');
    room.h.data('captions', enc({ speaker: 'Eva', text: 'Hello there', final: true }), 'agent');
    room.h.data('captions', enc({ speaker: 'Eva', text: 'Second', id: 'seg-9' }), 'agent');
    room.h.data('captions', new TextEncoder().encode('{bad'), 'agent');
    room.h.caption({ id: 'stream-1', speaker: 'agent', text: 'Third', final: true });
    const state = app.state;
    assert.equal(state, view.last);
    assert.equal(state.personaName, 'Eva');
    assert.equal(state.presence, 'paused');
    assert.equal(state.slide?.url, 'https://demo.example.test/s/1.png');
    assert.equal(state.speaking, true);
    assert.deepEqual(state.captions.map((c) => c.text), ['Second', 'Third']);
    assert.equal(state.captions[0]?.id, 'seg-9');
  });
});
