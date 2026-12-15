// Stage page logic without DOM or LiveKit, so it runs under `node --test`.

export const PRODUCT_TRACK = 'product';
export const CAPTIONS_TOPIC = 'captions';
export const STAGE_TOPIC = 'stage';
export const TRANSCRIPTION_STREAM = 'lk.transcription';
export const CAPTION_LINES = 2;
export const DEFAULT_LIVEKIT_URL = 'ws://127.0.0.1:7880';
export const MAX_CAPTION_CHARS = 500;

export interface StageConfig {
  readonly token: string;
  readonly livekitUrl: string;
  readonly captions: boolean;
}

/**
 * Reads `?t=<token>` (and `captions=off`) from the page URL. The LiveKit server URL comes from the build
 * (`VITE_LIVEKIT_URL`), never from the query string, so a crafted link cannot send the token elsewhere.
 */
export function parseConfig(search: string, livekitUrl: string | undefined): StageConfig {
  const params = new URLSearchParams(search);
  const token = params.get('t') ?? '';
  if (!/^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$/.test(token)) {
    throw new Error('missing or malformed token');
  }
  const url = livekitUrl && livekitUrl.length > 0 ? livekitUrl : DEFAULT_LIVEKIT_URL;
  if (!/^wss?:\/\//.test(url)) throw new Error('LiveKit URL must be ws:// or wss://');
  return { token, livekitUrl: url, captions: params.get('captions') !== 'off' };
}

export interface Caption {
  readonly id: string;
  readonly speaker: string;
  readonly text: string;
  readonly final: boolean;
}

/** Last CAPTION_LINES captions; an update to a segment that is still shown replaces it in place. */
export function addCaption(lines: readonly Caption[], caption: Caption): readonly Caption[] {
  const text = caption.text.trim().slice(0, MAX_CAPTION_CHARS);
  if (text.length === 0) return lines;
  const next = { ...caption, text };
  const index = lines.findIndex((line) => line.id === caption.id);
  const updated = index >= 0 ? lines.map((line, i) => (i === index ? next : line)) : [...lines, next];
  return updated.slice(-CAPTION_LINES);
}

/** `{speaker, text, final}` from the `captions` data topic (06-frontend.md 1.4); null if malformed. */
export function parseCaptionMessage(payload: Uint8Array, fallbackId: string): Caption | null {
  try {
    const value: unknown = JSON.parse(new TextDecoder().decode(payload));
    if (typeof value !== 'object' || value === null) return null;
    const { speaker, text, final, id } = value as Record<string, unknown>;
    if (typeof text !== 'string' || typeof speaker !== 'string') return null;
    return {
      id: typeof id === 'string' ? id : fallbackId,
      speaker: speaker.slice(0, 40),
      text: text.slice(0, MAX_CAPTION_CHARS),
      final: final !== false,
    };
  } catch {
    return null;
  }
}

/** Payload posted once on the `stage` topic when the first product frame has rendered. */
export function stageReadyMessage(renderedAtMs: number, loadedAtMs: number): Uint8Array<ArrayBuffer> {
  return new TextEncoder().encode(
    JSON.stringify({ type: 'stage_ready', first_frame_ms: Math.round(renderedAtMs - loadedAtMs) }),
  );
}

/** The page URL without the room token, for history.replaceState once the token has been read. */
export function urlWithoutToken(href: string): string {
  const url = new URL(href);
  url.searchParams.delete('t');
  return url.pathname + (url.search === '?' ? '' : url.search) + url.hash;
}

/** WebSocket origin for the page's CSP `connect-src`, from the build's LiveKit URL. */
export function livekitOrigin(livekitUrl: string | undefined): string {
  const url = new URL(livekitUrl && livekitUrl.length > 0 ? livekitUrl : DEFAULT_LIVEKIT_URL);
  if (url.protocol !== 'ws:' && url.protocol !== 'wss:') throw new Error('LiveKit URL must be ws:// or wss://');
  return `${url.protocol}//${url.host}`;
}

/** Caption ids for `captions` messages without one: partials share an id until a final line closes it. */
export class CaptionIds {
  private readonly seq = new Map<string, number>();

  next(speaker: string, final: boolean): string {
    const n = this.seq.get(speaker) ?? 0;
    if (final) this.seq.set(speaker, n + 1);
    return `${speaker}-${n}`;
  }
}

/** Only the agent's audio is played into the meeting; every other participant's audio is ignored. */
export function shouldPlayAudio(isAgent: boolean, trackKind: string): boolean {
  return isAgent && trackKind === 'audio';
}

export const MAX_PERSONA_NAME_CHARS = 40;
export type PresenceState = 'active' | 'paused';

/** Commands the agent posts on the `stage` topic (agent -> stage page). ADR 0025 defines the payloads. */
export type StageMessage =
  | { readonly kind: 'persona'; readonly name: string }
  | { readonly kind: 'presence'; readonly state: PresenceState }
  | { readonly kind: 'slide'; readonly deckId: string; readonly index: number; readonly url: string }
  | { readonly kind: 'product' };

/**
 * Slide images must be same-origin (the page CSP allows `img-src 'self'`), so a message cannot make the page
 * load a third-party URL. Returns the absolute URL or null.
 */
export function sameOriginUrl(raw: string, pageOrigin: string): string | null {
  try {
    const url = new URL(raw, pageOrigin);
    if (url.origin !== pageOrigin || (url.protocol !== 'http:' && url.protocol !== 'https:')) return null;
    return url.href;
  } catch {
    return null;
  }
}

function parseSlide(value: Record<string, unknown>, pageOrigin: string): StageMessage | null {
  const { deck_id: deckId, slide_index: index, url } = value;
  if (typeof deckId !== 'string' || deckId.length === 0 || deckId.length > 64) return null;
  if (typeof index !== 'number' || !Number.isInteger(index) || index < -1) return null;
  if (index === -1) return { kind: 'product' };
  if (typeof url !== 'string') return null;
  const href = sameOriginUrl(url, pageOrigin);
  return href === null ? null : { kind: 'slide', deckId, index, url: href };
}

/** Parses one `stage` topic payload; null for malformed or unknown messages (they are ignored). */
export function parseStageMessage(payload: Uint8Array, pageOrigin: string): StageMessage | null {
  let value: unknown;
  try {
    value = JSON.parse(new TextDecoder().decode(payload));
  } catch {
    return null;
  }
  if (typeof value !== 'object' || value === null) return null;
  const record = value as Record<string, unknown>;
  switch (record['type']) {
    case 'persona': {
      const name = record['name'];
      if (typeof name !== 'string' || name.trim().length === 0) return null;
      return { kind: 'persona', name: name.trim().slice(0, MAX_PERSONA_NAME_CHARS) };
    }
    case 'presence': {
      const state = record['state'];
      return state === 'active' || state === 'paused' ? { kind: 'presence', state } : null;
    }
    case 'slide':
      return parseSlide(record, pageOrigin);
    default:
      return null;
  }
}
