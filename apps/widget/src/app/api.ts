// POST /v1/sessions (03-api.md section 4.1): widget channel with X-Widget-Key (+ the browser's Origin), or link
// channel with the share-link token. The response is validated before anything uses it.
import { safeUrl, type Prefill, type WidgetConfig } from '../shared/config.ts';
import type { CaptchaChallenge } from './captcha.ts';

export interface Persona {
  readonly name: string;
  readonly avatarUrl: string;
  readonly languages: readonly string[];
}

export interface StartedSession {
  readonly sessionId: string;
  readonly livekitUrl: string;
  readonly token: string;
  readonly persona: Persona;
  readonly maxMinutes: number;
}

export type ApiErrorKind = 'no_capacity' | 'rate_limited' | 'captcha_required' | 'unavailable' | 'rejected' | 'network';

export class ApiError extends Error {
  readonly kind: ApiErrorKind;
  readonly status: number;
  readonly retryAfterS: number;
  /** Set for `captcha_required`: the challenge to show before retrying (ADR 0045). */
  readonly challenge: CaptchaChallenge | null;

  constructor(kind: ApiErrorKind, status: number, retryAfterS: number, challenge: CaptchaChallenge | null = null) {
    super(`session request failed: ${kind} (${status})`);
    this.name = 'ApiError';
    this.kind = kind;
    this.status = status;
    this.retryAfterS = retryAfterS;
    this.challenge = challenge;
  }
}

export interface StartRequest {
  readonly language: string;
  readonly prefill: Prefill;
  readonly pageUrl: string;
  /** Token from a solved CAPTCHA, sent as X-Captcha-Token. */
  readonly captchaToken?: string;
}

export type SessionApi = (request: StartRequest, signal: AbortSignal) => Promise<StartedSession>;

const UTM_KEYS = ['source', 'medium', 'campaign', 'term', 'content'] as const;

/** utm_* parameters of the host page, as `{source: ...}`. */
export function utmFrom(pageUrl: string): Record<string, string> | null {
  let params: URLSearchParams;
  try {
    params = new URL(pageUrl).searchParams;
  } catch {
    return null;
  }
  const entries = UTM_KEYS.flatMap((key) => {
    const value = params.get(`utm_${key}`);
    return value ? [[key, value.slice(0, 200)] as const] : [];
  });
  return entries.length > 0 ? Object.fromEntries(entries) : null;
}

/** The host page URL without query and fragment (they may hold personal data); utm values are sent separately. */
export function pageUrlFor(href: string): string | null {
  try {
    const url = new URL(href);
    if (url.protocol !== 'https:' && url.protocol !== 'http:') return null;
    return (url.origin + url.pathname).slice(0, 2000);
  } catch {
    return null;
  }
}

export function requestBody(config: WidgetConfig, request: StartRequest): Record<string, unknown> {
  const link = config.linkToken !== '';
  const { name = null, email = null, company = null } = request.prefill;
  const hasVisitor = name !== null || email !== null || company !== null;
  return {
    app_id: link ? (config.appId || null) : config.appId,
    channel: link ? 'link' : 'widget',
    link_token: link ? config.linkToken : null,
    visitor: hasVisitor ? { name, email, company } : null,
    language: request.language === 'auto' ? null : request.language,
    page_url: pageUrlFor(request.pageUrl),
    utm: utmFrom(request.pageUrl),
  };
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** Validates the 201 body; throws ApiError('unavailable') when it is not the documented shape. */
export function parseSession(value: unknown): StartedSession {
  const bad = (): never => {
    throw new ApiError('unavailable', 201, 0);
  };
  if (!isRecord(value)) return bad();
  const { session_id: id, livekit_url: url, token, persona, max_minutes: max } = value;
  if (typeof id !== 'string' || typeof token !== 'string' || token.length === 0) return bad();
  if (typeof url !== 'string' || !/^wss?:\/\//.test(url)) return bad();
  const p = isRecord(persona) ? persona : {};
  const languages = Array.isArray(p['languages'])
    ? p['languages'].filter((item): item is string => typeof item === 'string').slice(0, 12)
    : [];
  return {
    sessionId: id,
    livekitUrl: url,
    token,
    persona: {
      name: typeof p['name'] === 'string' && p['name'].trim() ? p['name'].trim().slice(0, 40) : 'Demo assistant',
      avatarUrl: typeof p['avatar_url'] === 'string' ? safeUrl(p['avatar_url']) : '',
      languages,
    },
    maxMinutes: typeof max === 'number' && max > 0 && max <= 240 ? Math.floor(max) : 30,
  };
}

const CAPTCHA_TYPE = 'https://errors.demoagent.dev/captcha_required';

/** The challenge of a 429 `captcha_required` problem body (03-api.md section 3), or null for any other body. */
export function parseChallenge(value: unknown): CaptchaChallenge | null {
  if (!isRecord(value) || value['type'] !== CAPTCHA_TYPE) return null;
  const captcha = value['captcha'];
  const provider = isRecord(captcha) && typeof captcha['provider'] === 'string' ? captcha['provider'] : 'none';
  const siteKey = isRecord(captcha) && typeof captcha['site_key'] === 'string' ? captcha['site_key'].slice(0, 200) : '';
  return { provider: /^[a-z]{1,20}$/.test(provider) ? provider : 'none', siteKey };
}

function errorKind(status: number): ApiErrorKind {
  if (status === 503) return 'no_capacity';
  if (status === 429) return 'rate_limited';
  if (status >= 500) return 'unavailable';
  return 'rejected';
}

/** Session API over fetch. No cookies (`credentials: 'omit'`): the widget never uses them. */
export function httpSessionApi(config: WidgetConfig, fetchFn: typeof fetch = fetch): SessionApi {
  return async (request, signal) => {
    const headers: Record<string, string> = { 'Content-Type': 'application/json' };
    if (!config.linkToken) headers['X-Widget-Key'] = config.key;
    if (request.captchaToken) headers['X-Captcha-Token'] = request.captchaToken.slice(0, 4096);
    let response: Response;
    try {
      response = await fetchFn(`${config.apiBase}/v1/sessions`, {
        method: 'POST',
        headers,
        body: JSON.stringify(requestBody(config, request)),
        credentials: 'omit',
        mode: 'cors',
        signal,
      });
    } catch (error) {
      if (signal.aborted) throw error;
      throw new ApiError('network', 0, 0);
    }
    if (response.status === 429) {
      const challenge = parseChallenge(await response.json().catch(() => null));
      if (challenge) throw new ApiError('captcha_required', 429, 0, challenge);
    }
    if (response.status !== 201 && response.status !== 200) {
      const retry = Number(response.headers.get('Retry-After') ?? '0');
      throw new ApiError(errorKind(response.status), response.status, Number.isFinite(retry) ? retry : 0);
    }
    return parseSession(await response.json().catch(() => null));
  };
}
