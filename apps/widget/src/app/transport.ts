// The room the widget joins, behind an interface: LiveKit in production (livekit-transport.ts), a fake in the
// Playwright E2E build (e2e/fake-transport.ts) because WebRTC cannot run there.
import type { Caption } from './messages.ts';

export type TransportEvent =
  | { readonly type: 'video'; readonly track: MediaStreamTrack | null }
  | { readonly type: 'audio'; readonly track: MediaStreamTrack | null }
  | { readonly type: 'data'; readonly topic: string; readonly payload: Uint8Array }
  | { readonly type: 'caption'; readonly caption: Caption }
  | { readonly type: 'speaking'; readonly speaking: boolean }
  | { readonly type: 'connection'; readonly state: 'reconnecting' | 'reconnected' | 'disconnected' }
  | { readonly type: 'agent_left' };

export interface Transport {
  /** Joins the room. Only events from the agent participant are passed on. */
  connect(url: string, token: string, onEvent: (event: TransportEvent) => void): Promise<void>;
  /** Publishes the visitor's microphone track (already obtained with the right constraints). */
  publishMic(track: MediaStreamTrack): Promise<void>;
  setMicEnabled(enabled: boolean): Promise<void>;
  send(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void>;
  disconnect(): Promise<void>;
}

export type TransportFactory = () => Promise<Transport>;
