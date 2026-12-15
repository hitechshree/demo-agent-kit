// Data channel payloads (06-frontend.md section 1.4). Everything from the room is untrusted: parsed defensively,
// length-capped, and later rendered with textContent only.
import { safeUrl } from '../shared/config.ts';

export const TOPIC = { captions: 'captions', chat: 'chat', ui: 'ui', telemetry: 'telemetry' } as const;
export const MAX_TEXT = 2000;
export const MAX_CAPTION = 500;

export interface Caption {
  readonly speaker: 'agent' | 'you';
  readonly text: string;
  readonly final: boolean;
  /** Segment id: partials of one utterance share it. Empty when the sender gave none. */
  readonly id: string;
}

export type UiMessage =
  | { readonly type: 'show_booking'; readonly url: string }
  | { readonly type: 'lead_form' }
  | { readonly type: 'end'; readonly summary: string }
  | { readonly type: 'recording'; readonly active: boolean }
  | { readonly type: 'lead_captured' }
  | { readonly type: 'booking_made' };

const decoder = new TextDecoder();
const encoder = new TextEncoder();

function json(payload: Uint8Array): Record<string, unknown> | null {
  try {
    const value: unknown = JSON.parse(decoder.decode(payload));
    return typeof value === 'object' && value !== null && !Array.isArray(value)
      ? (value as Record<string, unknown>)
      : null;
  } catch {
    return null;
  }
}

function text(value: unknown, max: number): string {
  return typeof value === 'string' ? value.trim().slice(0, max) : '';
}

/**
 * `captions`: `{speaker, text, final}` per spec. The Phase 1 worker still sends plain UTF-8 text (an agent line),
 * which is accepted as a final agent caption.
 */
export function parseCaption(payload: Uint8Array): Caption | null {
  const value = json(payload);
  if (value === null) {
    const plain = decoder.decode(payload).trim().slice(0, MAX_CAPTION);
    return plain ? { speaker: 'agent', text: plain, final: true, id: '' } : null;
  }
  const line = text(value['text'], MAX_CAPTION);
  if (!line) return null;
  const speaker = value['speaker'] === 'visitor' || value['speaker'] === 'you' || value['speaker'] === 'buyer' ? 'you' : 'agent';
  return { speaker, text: line, final: value['final'] !== false, id: text(value['id'], 80) };
}

/** `chat` from the agent: `{text}` or plain text. */
export function parseChat(payload: Uint8Array): string {
  const value = json(payload);
  return value === null ? decoder.decode(payload).trim().slice(0, MAX_TEXT) : text(value['text'], MAX_TEXT);
}

/** `ui` (agent -> widget). Unknown types and unsafe booking URLs are dropped. */
export function parseUi(payload: Uint8Array): UiMessage | null {
  const value = json(payload);
  if (value === null) return null;
  switch (value['type']) {
    case 'show_booking': {
      const url = safeUrl(text(value['url'], 2000));
      return url ? { type: 'show_booking', url } : null;
    }
    case 'lead_form':
      return { type: 'lead_form' };
    case 'end':
      return { type: 'end', summary: text(value['summary'], MAX_TEXT) };
    case 'recording':
      return { type: 'recording', active: value['active'] === true };
    case 'lead_captured':
      return { type: 'lead_captured' };
    case 'booking_made':
      return { type: 'booking_made' };
    default:
      return null;
  }
}

/** Widget -> agent chat is plain UTF-8 text, which is what the worker reads today (live.py). */
export function encodeChat(message: string): Uint8Array<ArrayBuffer> {
  return encoder.encode(message.trim().slice(0, MAX_TEXT));
}

export type Telemetry =
  | { readonly type: 'hello'; readonly visitor_id: string }
  | { readonly type: 'visibility'; readonly visible: boolean }
  | { readonly type: 'mic'; readonly enabled: boolean; readonly blocked: boolean }
  | { readonly type: 'language'; readonly language: string }
  | { readonly type: 'lead'; readonly name: string; readonly email: string; readonly company: string };

export function encodeTelemetry(message: Telemetry): Uint8Array<ArrayBuffer> {
  return encoder.encode(JSON.stringify(message));
}

export const CAPTION_LINES = 3;

/** Last CAPTION_LINES captions; a partial is replaced in place by later text of the same segment. */
export function addCaption(lines: readonly Caption[], caption: Caption): readonly Caption[] {
  const last = lines.at(-1);
  const sameSegment = (line: Caption): boolean =>
    caption.id ? line.id === caption.id : line === last && !line.final && line.speaker === caption.speaker;
  const index = lines.findIndex(sameSegment);
  const updated = index >= 0 ? lines.map((line, i) => (i === index ? caption : line)) : [...lines, caption];
  return updated.slice(-CAPTION_LINES);
}
