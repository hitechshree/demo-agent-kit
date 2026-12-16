import { vi } from 'vitest';

import type { StartedSession } from '../src/app/api.ts';
import type { Transport, TransportEvent } from '../src/app/transport.ts';
import { parseConfig, type WidgetConfig } from '../src/shared/config.ts';

export const KEY = 'pk_test_unit_key';
export const APP = '0193c6a1-0000-7000-8000-000000000001';
export const SCRIPT = 'https://cdn.example.test/widget/v1/widget.js';

export function config(data: Record<string, string> = {}): WidgetConfig {
  return parseConfig({ key: KEY, app: APP, ...data }, SCRIPT);
}

export const SESSION: StartedSession = {
  sessionId: 's-1',
  livekitUrl: 'wss://lk.example.test',
  token: 'tok',
  persona: { name: 'Ava', avatarUrl: '', languages: ['en', 'hi'] },
  maxMinutes: 30,
};

export class FakeTransport implements Transport {
  emit: (event: TransportEvent) => void = () => undefined;
  readonly sent: { topic: string; text: string }[] = [];
  readonly published: MediaStreamTrack[] = [];
  micEnabled = true;
  disconnected = false;
  failPublish = false;
  connectGate: Promise<void> = Promise.resolve();

  async connect(_url: string, _token: string, onEvent: (event: TransportEvent) => void): Promise<void> {
    this.emit = onEvent;
    await this.connectGate;
  }

  async publishMic(track: MediaStreamTrack): Promise<void> {
    if (this.failPublish) throw new Error('publish failed');
    this.published.push(track);
  }

  async setMicEnabled(enabled: boolean): Promise<void> {
    this.micEnabled = enabled;
  }

  async send(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void> {
    this.sent.push({ topic, text: new TextDecoder().decode(payload) });
  }

  async disconnect(): Promise<void> {
    this.disconnected = true;
  }

  data(topic: string, value: unknown): void {
    const text = typeof value === 'string' ? value : JSON.stringify(value);
    this.emit({ type: 'data', topic, payload: new TextEncoder().encode(text) });
  }
}

export function fakeTrack(): MediaStreamTrack {
  return { enabled: true, stop: vi.fn(), kind: 'audio' } as unknown as MediaStreamTrack;
}

export const flush = async (): Promise<void> => {
  for (let i = 0; i < 10; i++) await Promise.resolve();
};
