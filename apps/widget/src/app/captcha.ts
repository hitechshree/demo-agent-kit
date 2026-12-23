// CAPTCHA step (ADR 0045). Loaded as its own lazy chunk only when POST /v1/sessions answers 429 captcha_required, so
// the widget's normal path pays nothing for it. Provider-neutral: each provider renders into a container and calls
// back with a token, which the widget sends as X-Captcha-Token on the retried request. The provider's script is
// fetched only here, from the provider's fixed URL (never from the API response).

export interface CaptchaChallenge {
  /** `turnstile`, `hcaptcha`, `fake` (local/dev/test API only), or `none` (no challenge can be solved). */
  readonly provider: string;
  /** The provider's public site key, from the 429 body. */
  readonly siteKey: string;
}

export interface CaptchaCallbacks {
  readonly onToken: (token: string) => void;
  readonly onError: () => void;
}

export interface CaptchaHandle {
  remove(): void;
}

export type CaptchaRender = (container: HTMLElement, siteKey: string, callbacks: CaptchaCallbacks) => Promise<CaptchaHandle>;

/** Token accepted by the API's FakeCaptchaVerifier (local/dev/test only; a real verifier rejects it). */
export const FAKE_TOKEN = 'fake-captcha-pass';

export const SCRIPTS = {
  turnstile: 'https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit',
  hcaptcha: 'https://js.hcaptcha.com/1/api.js?render=explicit&recaptchacompat=off',
} as const;

/** The explicit-render API that Turnstile and hCaptcha both expose on window. */
interface ExplicitRenderApi {
  render(container: HTMLElement, options: Record<string, unknown>): string | number;
  remove?(id: string | number): void;
}

const loading = new Map<string, Promise<void>>();

/** Adds the provider script once; resolves when it has loaded. */
export function loadScript(src: string): Promise<void> {
  const existing = loading.get(src);
  if (existing) return existing;
  const promise = new Promise<void>((resolve, reject) => {
    const script = document.createElement('script');
    script.src = src;
    script.async = true;
    script.addEventListener('load', () => resolve());
    script.addEventListener('error', () => {
      loading.delete(src);
      reject(new Error('captcha script failed to load'));
    });
    document.head.append(script);
  });
  loading.set(src, promise);
  return promise;
}

function globalApi(name: 'turnstile' | 'hcaptcha'): ExplicitRenderApi | null {
  const value: unknown = Reflect.get(window, name);
  return typeof value === 'object' && value !== null && typeof Reflect.get(value, 'render') === 'function'
    ? (value as ExplicitRenderApi)
    : null;
}

function explicitProvider(name: 'turnstile' | 'hcaptcha'): CaptchaRender {
  return async (container, siteKey, callbacks) => {
    await loadScript(SCRIPTS[name]);
    const api = globalApi(name);
    if (!api) throw new Error(`${name} did not load`);
    const id = api.render(container, {
      sitekey: siteKey,
      callback: (token: unknown) => {
        if (typeof token === 'string' && token.length > 0) callbacks.onToken(token);
      },
      'error-callback': () => callbacks.onError(),
      'expired-callback': () => callbacks.onError(),
    });
    return { remove: () => api.remove?.(id) };
  };
}

/** Test and local double: one button that yields the fake token. */
const fakeProvider: CaptchaRender = async (container, _siteKey, callbacks) => {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'primary';
  button.textContent = "I'm not a robot (test check)";
  button.addEventListener('click', () => callbacks.onToken(FAKE_TOKEN));
  container.append(button);
  button.focus();
  return { remove: () => button.remove() };
};

/** The renderer for `provider`, or null when the widget cannot show that challenge. */
export function captchaProvider(provider: string): CaptchaRender | null {
  switch (provider) {
    case 'turnstile':
    case 'hcaptcha':
      return explicitProvider(provider);
    case 'fake':
      return fakeProvider;
    default:
      return null;
  }
}
