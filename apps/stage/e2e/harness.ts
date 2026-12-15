// Test harness: the real StageApp and DomStageView driven by an in-page fake room (WebRTC is not available in
// tests). Built only by e2e/vite.e2e.config.ts; never part of the production bundle.
import '../src/stage.css';

import { StageApp, type StageRoom, type StageRoomHandlers } from '../src/app.ts';
import type { Caption } from '../src/stage.ts';
import { DomStageView } from '../src/view.ts';
import slideUrl from './slide.svg?url';

/** A deterministic, text-free "product screen" so screenshots do not depend on fonts. */
function productStream(): MediaStream {
  const canvas = document.createElement('canvas');
  canvas.width = 1280;
  canvas.height = 720;
  const ctx = canvas.getContext('2d');
  if (ctx === null) throw new Error('no 2d context');
  const paint = (): void => {
    const box = (color: string, x: number, y: number, w: number, h: number): void => {
      ctx.fillStyle = color;
      ctx.fillRect(x, y, w, h);
    };
    box('#ffffff', 0, 0, 1280, 720);
    box('#212529', 0, 0, 220, 720);
    box('#e9ecef', 220, 0, 1060, 64);
    for (let i = 0; i < 6; i += 1) box(i === 1 ? '#4c6ef5' : '#495057', 24, 96 + i * 48, 172, 24);
    for (let i = 0; i < 3; i += 1) box('#f1f3f5', 252 + i * 336, 96, 312, 140);
    const bars = [180, 260, 140, 320, 220, 280, 200];
    bars.forEach((h, i) => box('#4c6ef5', 300 + i * 120, 660 - h, 72, h));
  };
  paint();
  setInterval(paint, 100); // a canvas stream emits frames only when the canvas is painted
  return canvas.captureStream(30);
}

class FakeStageRoom implements StageRoom {
  readonly published: unknown[] = [];
  private handlers: StageRoomHandlers | undefined;

  listen(handlers: StageRoomHandlers): void {
    this.handlers = handlers;
  }

  get h(): StageRoomHandlers {
    if (this.handlers === undefined) throw new Error('not listening');
    return this.handlers;
  }

  async connect(): Promise<void> {
    // As in a real room: the agent is present and its product track is subscribed right after connecting.
    queueMicrotask(() =>
      this.h.productVideo({
        attach: (video) => {
          video.srcObject = productStream();
        },
      }),
    );
  }

  async startAudio(): Promise<boolean> {
    return true;
  }

  async publish(topic: string, payload: Uint8Array): Promise<void> {
    this.published.push({ topic, ...(JSON.parse(new TextDecoder().decode(payload)) as object) });
  }
}

const room = new FakeStageRoom();
const captions = new URLSearchParams(location.search).get('captions') !== 'off';
const clock = {
  now: () => performance.now(),
  sleep: (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms)),
};
const app = new StageApp(room, new DomStageView(document), { captions, pageOrigin: location.origin, clock });
void app.start();

const stageTest = {
  slideUrl,
  published: room.published,
  /** A data message from the agent participant. */
  send: (topic: string, message: unknown): void =>
    room.h.data(topic, new TextEncoder().encode(JSON.stringify(message)), 'agent'),
  caption: (caption: Caption): void => room.h.caption(caption),
  speaking: (speaking: boolean): void => room.h.speaking(speaking),
  agentName: (name: string): void => room.h.agentName(name),
};

declare global {
  interface Window {
    stageTest: typeof stageTest;
  }
}
window.stageTest = stageTest;
