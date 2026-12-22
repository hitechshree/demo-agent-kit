// Embed configuration from the <script> tag's data attributes (06-frontend.md section 1.1). Shared by the loader
// and the app; pure functions only, so it runs under Vitest without a page.

export type Position = 'bottom-right' | 'bottom-left';
export type Theme = 'auto' | 'light' | 'dark';
export type Mode = 'modal' | 'fullscreen';

export interface Prefill {
  readonly name?: string;
  readonly email?: string;
  readonly company?: string;
}

export interface WidgetConfig {
  /** Publishable key `pk_...`, sent as X-Widget-Key (widget channel). Empty for share links. */
  readonly key: string;
  /** Target app id (widget channel). */
  readonly appId: string;
  /** Share-link token (link channel, set by the Gateway's /d/<slug>/<token> page). */
  readonly linkToken: string;
  readonly position: Position;
  readonly label: string;
  /** `auto` or a language code; the picker's initial value. */
  readonly language: string;
  /** Extra languages offered in the intro picker (`data-languages="en,hi"`). */
  readonly languages: readonly string[];
  readonly theme: Theme;
  readonly mode: Mode;
  /** Open on load (`data-open="true"`, the link page) in addition to `?demo=open`. */
  readonly openOnLoad: boolean;
  /** Product name for "Opening <product>..." (`data-product`). */
  readonly product: string;
  /** Fallback booking link for the ended and error screens (`data-booking-url`, https only). */
  readonly bookingUrl: string;
  /** Origin of the public API (`data-api`, default: the origin the script was loaded from). */
  readonly apiBase: string;
  /** Privacy notice link (`data-privacy-url`, https only). */
  readonly privacyUrl: string;
  /** URL of widget-app.js, next to widget.js. */
  readonly appUrl: string;
  /** Offer "Join my meeting instead" (`data-meeting-join="true"`, widget channel only; ADR 0034). */
  readonly meetingJoin: boolean;
}

export const DEFAULT_LABEL = 'See it live';
export const APP_FILE = 'widget-app.js';
const LANGUAGE = /^(auto|[a-z]{2,3}(-[A-Za-z0-9]{2,8})?)$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const KEY = /^pk_[A-Za-z0-9_]{4,120}$/;
const LINK_TOKEN = /^[A-Za-z0-9_-]{8,100}$/;
const MAX_LABEL = 40;

/** An absolute https URL (http only for localhost), or empty: links from data attributes or the agent are untrusted. */
export function safeUrl(value: string | null | undefined): string {
  if (!value) return '';
  try {
    const url = new URL(value);
    const local = url.hostname === 'localhost' || url.hostname === '127.0.0.1';
    return url.protocol === 'https:' || (url.protocol === 'http:' && local) ? url.href : '';
  } catch {
    return '';
  }
}

function pick<T extends string>(value: string | undefined, allowed: readonly T[], fallback: T): T {
  return allowed.find((item) => item === value) ?? fallback;
}

function clean(value: string | undefined, pattern: RegExp): string {
  const trimmed = (value ?? '').trim();
  return pattern.test(trimmed) ? trimmed : '';
}

function languages(value: string | undefined): readonly string[] {
  const list = (value ?? '')
    .split(',')
    .map((item) => item.trim())
    .filter((item) => item !== 'auto' && LANGUAGE.test(item));
  return [...new Set(list)].slice(0, 12);
}

/** Origin of an http(s) URL, or empty. */
function originOf(value: string): string {
  try {
    const url = new URL(value);
    return url.protocol === 'https:' || url.protocol === 'http:' ? url.origin : '';
  } catch {
    return '';
  }
}

/**
 * Reads the data attributes of the embedding script. `scriptSrc` is the absolute URL widget.js was loaded from:
 * widget-app.js is resolved next to it and the API defaults to its origin.
 */
export function parseConfig(data: Readonly<Record<string, string | undefined>>, scriptSrc: string): WidgetConfig {
  const scriptOrigin = originOf(scriptSrc);
  const api = data['api'] ? originOf(safeUrl(data['api'])) : scriptOrigin;
  const label = (data['label'] ?? '').trim().slice(0, MAX_LABEL);
  return {
    key: clean(data['key'], KEY),
    appId: clean(data['app'], UUID).toLowerCase(),
    linkToken: clean(data['linkToken'], LINK_TOKEN),
    position: pick(data['position'], ['bottom-right', 'bottom-left'], 'bottom-right'),
    label: label.length > 0 ? label : DEFAULT_LABEL,
    language: clean(data['language'], LANGUAGE) || 'auto',
    languages: languages(data['languages']),
    theme: pick(data['theme'], ['auto', 'light', 'dark'], 'auto'),
    mode: pick(data['mode'], ['modal', 'fullscreen'], 'modal'),
    openOnLoad: data['open'] === 'true',
    product: (data['product'] ?? '').trim().slice(0, 60) || 'the product',
    bookingUrl: safeUrl(data['bookingUrl']),
    apiBase: api,
    privacyUrl: safeUrl(data['privacyUrl']),
    appUrl: scriptOrigin ? new URL(APP_FILE, scriptSrc).href : '',
    meetingJoin: data['meetingJoin'] === 'true',
  };
}

/** True when the page URL asks for the demo to open on load (`?demo=open`). */
export function wantsOpen(search: string): boolean {
  return new URLSearchParams(search).get('demo') === 'open';
}

/** Problems that stop the widget from starting a session; empty when the config is usable. */
export function configProblems(config: WidgetConfig): readonly string[] {
  const problems: string[] = [];
  if (!config.apiBase) problems.push('api origin unknown');
  if (!config.appUrl) problems.push('script URL unknown');
  if (!config.linkToken && (!config.key || !config.appId)) problems.push('data-key and data-app are required');
  return problems;
}

/** Keeps only short string prefill fields; the host page's values are untrusted too. */
export function cleanPrefill(value: unknown): Prefill {
  if (typeof value !== 'object' || value === null) return {};
  const source = value as Record<string, unknown>;
  const field = (name: string, max: number): string | undefined => {
    const item = source[name];
    return typeof item === 'string' && item.trim().length > 0 ? item.trim().slice(0, max) : undefined;
  };
  const name = field('name', 120);
  const email = field('email', 320);
  const company = field('company', 200);
  return {
    ...(name === undefined ? {} : { name }),
    ...(email !== undefined && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email) ? { email } : {}),
    ...(company === undefined ? {} : { company }),
  };
}
