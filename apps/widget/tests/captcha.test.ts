import { afterEach, describe, expect, it, vi } from 'vitest';

import { ApiError, httpSessionApi, parseChallenge } from '../src/app/api.ts';
import { captchaProvider, FAKE_TOKEN, loadScript, SCRIPTS } from '../src/app/captcha.ts';
import { WidgetController, type ControllerDeps } from '../src/app/controller.ts';
import { mount } from '../src/app/index.ts';
import { config, FakeTransport, fakeTrack, flush, SESSION } from './helpers.ts';

const CAPTCHA_BODY = {
  type: 'https://errors.demoagent.dev/captcha_required', status: 429, title: 'CAPTCHA required',
  captcha: { provider: 'fake', site_key: 'fake-site-key' },
};

function response(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), { status });
}

afterEach(() => {
  vi.unstubAllGlobals();
  document.head.querySelectorAll('script').forEach((s) => s.remove());
  Reflect.deleteProperty(window, 'turnstile');
  Reflect.deleteProperty(window, 'hcaptcha');
});

describe('parseChallenge', () => {
  it('reads provider and site key from the captcha_required problem', () => {
    expect(parseChallenge(CAPTCHA_BODY)).toEqual({ provider: 'fake', siteKey: 'fake-site-key' });
  });

  it('ignores other problems and cleans odd values', () => {
    expect(parseChallenge({ type: 'https://errors.demoagent.dev/rate_limited' })).toBeNull();
    expect(parseChallenge(null)).toBeNull();
    expect(parseChallenge({ type: CAPTCHA_BODY.type })).toEqual({ provider: 'none', siteKey: '' });
    expect(parseChallenge({ type: CAPTCHA_BODY.type, captcha: { provider: '<script>', site_key: 7 } }))
      .toEqual({ provider: 'none', siteKey: '' });
  });
});

describe('httpSessionApi and the captcha', () => {
  const request = { language: 'en', prefill: {}, pageUrl: 'https://acme.test/' };

  it('turns a captcha_required 429 into an ApiError with the challenge', async () => {
    const fetchFn = vi.fn(async () => response(429, CAPTCHA_BODY));
    const error = await httpSessionApi(config(), fetchFn)(request, new AbortController().signal).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({ kind: 'captcha_required', challenge: { provider: 'fake' } });
  });

  it('sends the token as X-Captcha-Token, never in the body', async () => {
    const fetchFn = vi.fn(async () => response(201, {
      session_id: 's', livekit_url: 'wss://x.test', token: 't', persona: {}, max_minutes: 10,
    }));
    await httpSessionApi(config(), fetchFn)({ ...request, captchaToken: 'tok-1' }, new AbortController().signal);
    const [, init] = fetchFn.mock.calls[0] as unknown as [string, RequestInit];
    expect(init.headers).toMatchObject({ 'X-Captcha-Token': 'tok-1' });
    expect(String(init.body)).not.toContain('tok-1');
  });
});

describe('providers', () => {
  it('knows turnstile, hcaptcha and the fake; nothing else', () => {
    expect(captchaProvider('turnstile')).toBeTypeOf('function');
    expect(captchaProvider('hcaptcha')).toBeTypeOf('function');
    expect(captchaProvider('fake')).toBeTypeOf('function');
    expect(captchaProvider('none')).toBeNull();
    expect(captchaProvider('other')).toBeNull();
  });

  it('the fake renders one button that yields the fake token', async () => {
    const container = document.createElement('div');
    document.body.append(container);
    const onToken = vi.fn();
    const handle = await captchaProvider('fake')?.(container, 'k', { onToken, onError: vi.fn() });
    container.querySelector('button')?.click();
    expect(onToken).toHaveBeenCalledWith(FAKE_TOKEN);
    handle?.remove();
    expect(container.querySelector('button')).toBeNull();
    container.remove();
  });

  it.each(['turnstile', 'hcaptcha'] as const)('%s loads its script once and renders explicitly', async (name) => {
    let options: Record<string, unknown> = {};
    const remove = vi.fn();
    Reflect.set(window, name, { render: (_c: HTMLElement, o: Record<string, unknown>) => { options = o; return 'w1'; }, remove });
    const onToken = vi.fn();
    const onError = vi.fn();
    const render = captchaProvider(name);
    const loaded = render?.(document.createElement('div'), 'site-1', { onToken, onError });
    const script = document.head.querySelector<HTMLScriptElement>(`script[src="${SCRIPTS[name]}"]`);
    expect(script).not.toBeNull();
    script?.dispatchEvent(new Event('load'));
    const handle = await loaded;
    expect(options['sitekey']).toBe('site-1');
    (options['callback'] as (t: unknown) => void)('token-x');
    (options['callback'] as (t: unknown) => void)('');
    expect(onToken).toHaveBeenCalledTimes(1);
    (options['error-callback'] as () => void)();
    (options['expired-callback'] as () => void)();
    expect(onError).toHaveBeenCalledTimes(2);
    handle?.remove();
    expect(remove).toHaveBeenCalledWith('w1');
    await loadScript(SCRIPTS[name]);
    expect(document.head.querySelectorAll(`script[src="${SCRIPTS[name]}"]`)).toHaveLength(1);
  });

  it('fails when the script fails or the global is missing', async () => {
    // happy-dom reports disabled script loads as success, so keep this script out of the document.
    const appended: (Node | string)[] = [];
    const append = vi.spyOn(document.head, 'append').mockImplementation((...nodes) => { appended.push(...nodes); });
    const failing = loadScript('https://captcha.example.test/fail.js');
    const script = appended[0];
    if (script instanceof HTMLScriptElement) script.dispatchEvent(new Event('error'));
    await expect(failing).rejects.toThrow('failed to load');
    append.mockRestore();
    const render = captchaProvider('turnstile')?.(document.createElement('div'), 'k', { onToken: vi.fn(), onError: vi.fn() });
    document.head.querySelector(`script[src="${SCRIPTS.turnstile}"]`)?.dispatchEvent(new Event('load'));
    await expect(render).rejects.toThrow('did not load');
  });
});

describe('controller captcha step', () => {
  function controller(api: ControllerDeps['api'], loadCaptcha?: ControllerDeps['loadCaptcha']): {
    c: WidgetController; emitted: string[]; transport: FakeTransport;
  } {
    const emitted: string[] = [];
    const transport = new FakeTransport();
    const c = new WidgetController({
      config: config(), api, createTransport: async () => transport, getMic: async () => fakeTrack(),
      emit: (event) => emitted.push(event), visitorId: () => 'v', pageUrl: () => 'https://acme.test/', onChange: () => undefined,
      ...(loadCaptcha ? { loadCaptcha } : {}),
    });
    return { c, emitted, transport };
  }

  const challenge = { provider: 'fake', siteKey: 'fake-site-key' };

  it('shows the captcha, then retries with the token and goes live', async () => {
    const api = vi.fn<ControllerDeps['api']>()
      .mockRejectedValueOnce(new ApiError('captcha_required', 429, 0, challenge))
      .mockResolvedValueOnce(SESSION);
    const { c, emitted } = controller(api, async (p) => captchaProvider(p));
    c.open();
    await c.start('chat');
    expect(c.current).toMatchObject({ phase: 'captcha', captcha: challenge, captchaRetry: false });
    const box = document.createElement('div');
    await c.mountCaptcha(box);
    box.querySelector('button')?.click();
    await flush();
    expect(api.mock.calls[1]?.[0]).toMatchObject({ captchaToken: FAKE_TOKEN });
    expect(c.current.phase).toBe('live');
    expect(emitted).toContain('error');
  });

  it('says so when the token was rejected, and cancel closes', async () => {
    const api = vi.fn<ControllerDeps['api']>(async () => { throw new ApiError('captcha_required', 429, 0, challenge); });
    const { c } = controller(api, async (p) => captchaProvider(p));
    c.open();
    await c.start('chat', 'bad-token');
    expect(c.current).toMatchObject({ phase: 'captcha', captchaRetry: true });
    c.close();
    expect(c.current.phase).toBe('idle');
  });

  it('a provider the widget cannot show, a missing loader or a render error ends in the error screen', async () => {
    for (const loader of [async () => null, undefined, async () => async () => { throw new Error('x'); }] as const) {
      const api = vi.fn<ControllerDeps['api']>(async () => { throw new ApiError('captcha_required', 429, 0, challenge); });
      const { c, emitted } = controller(api, loader);
      c.open();
      await c.start('chat');
      await c.mountCaptcha(document.createElement('div'));
      expect(c.current.phase).toBe('error');
      expect(c.current.errorMessage).toContain('security check');
      expect(emitted).toContain('error');
    }
  });

  it('provider none (no verifier) is shown as rate limited', async () => {
    const api = vi.fn<ControllerDeps['api']>(async () => {
      throw new ApiError('captcha_required', 429, 0, { provider: 'none', siteKey: '' });
    });
    const { c } = controller(api);
    c.open();
    await c.start('chat');
    expect(c.current.phase).toBe('error');
    expect(c.current.errorMessage).toContain('Too many');
  });

  it('mountCaptcha outside the captcha step does nothing', async () => {
    const { c } = controller(async () => SESSION);
    await c.mountCaptcha(document.createElement('div'));
    expect(c.current.phase).toBe('idle');
  });
});

describe('view captcha step', () => {
  it('renders the check in the dialog and starts the demo after it is solved', async () => {
    const host = document.createElement('div');
    document.body.append(host);
    const root = host.attachShadow({ mode: 'open' });
    let calls = 0;
    const app = mount({ root, config: config(), emit: () => undefined, restoreFocus: () => undefined }, {
      api: async (request) => {
        calls += 1;
        if (!request.captchaToken) throw new ApiError('captcha_required', 429, 0, challenge());
        return SESSION;
      },
      createTransport: async () => new FakeTransport(),
      getMic: async () => fakeTrack(),
    });
    function challenge(): { provider: string; siteKey: string } {
      return { provider: 'fake', siteKey: 'k' };
    }

    app.open();
    [...root.querySelectorAll('button')].find((b) => b.textContent === 'Chat instead')?.click();
    await flush();
    await new Promise((resolve) => setTimeout(resolve, 0));
    await flush();
    expect(root.querySelector('[aria-label="Security check"]')?.textContent).toContain('One quick check');
    root.querySelector<HTMLButtonElement>('.captcha button')?.click();
    await flush();
    expect(calls).toBe(2);
    expect(root.querySelector('video')).not.toBeNull();
    app.close();
    host.remove();
  });

  it('cancel in the check closes the dialog', async () => {
    const host = document.createElement('div');
    document.body.append(host);
    const root = host.attachShadow({ mode: 'open' });
    const app = mount({ root, config: config(), emit: () => undefined, restoreFocus: () => undefined }, {
      api: async () => { throw new ApiError('captcha_required', 429, 0, { provider: 'fake', siteKey: 'k' }); },
      loadCaptcha: () => new Promise(() => undefined),
    });
    app.open();
    [...root.querySelectorAll('button')].find((b) => b.textContent === 'Chat instead')?.click();
    await flush();
    [...root.querySelectorAll('button')].find((b) => b.textContent === 'Cancel')?.click();
    expect(root.querySelector('[role="dialog"]')).toBeNull();
    host.remove();
  });
});
