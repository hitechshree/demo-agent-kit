import { afterEach, describe, expect, it, vi } from 'vitest';

import type { MountContext } from '../src/app/index.ts';
import { boot, findScript, HOST_TAG, type ImportApp } from '../src/shared/boot.ts';
import { APP, KEY } from './helpers.ts';

function script(attrs: Record<string, string> = { key: KEY, app: APP }): HTMLScriptElement {
  const element = document.createElement('script');
  element.src = 'https://cdn.example.test/widget/v1/widget.js';
  for (const [name, value] of Object.entries(attrs)) element.dataset[name] = value;
  return element;
}

function fakeApp() {
  const app = { open: vi.fn(), close: vi.fn() };
  const contexts: MountContext[] = [];
  const importApp = vi.fn<ImportApp>(async () => ({ mount: (context: MountContext) => (contexts.push(context), app) }));
  return { app, contexts, importApp };
}

const host = (): HTMLElement | null => document.querySelector(HOST_TAG);
const launcher = (): HTMLButtonElement | null | undefined => host()?.shadowRoot?.querySelector('button');
const settle = async (): Promise<void> => {
  for (let i = 0; i < 10; i++) await Promise.resolve();
};

afterEach(() => {
  document.body.replaceChildren();
  history.replaceState(null, '', '/');
});

describe('boot', () => {
  it('adds the host element with the launcher and emits ready', async () => {
    const { importApp } = fakeApp();
    const api = boot(script({ key: KEY, app: APP, label: 'Watch it', theme: 'dark', position: 'bottom-left' }), importApp);
    const ready = vi.fn();
    api.on('ready', ready);
    await settle();
    expect(host()?.getAttribute('data-theme')).toBe('dark');
    expect(launcher()?.textContent).toBe('Watch it');
    expect(launcher()?.className).toContain('left');
    expect(launcher()?.getAttribute('aria-haspopup')).toBe('dialog');
    expect(ready).toHaveBeenCalledWith({ version: '1' });
    expect(importApp).not.toHaveBeenCalled();
    expect(Object.isFrozen(api)).toBe(true);
  });

  it('preloads the app on hover or focus and opens it on click', async () => {
    const { app, importApp, contexts } = fakeApp();
    boot(script(), importApp);
    await settle();
    launcher()?.dispatchEvent(new Event('pointerenter'));
    launcher()?.dispatchEvent(new Event('focus'));
    expect(importApp).toHaveBeenCalledTimes(1);
    expect(importApp).toHaveBeenCalledWith('https://cdn.example.test/widget/v1/widget-app.js');
    launcher()?.click();
    await settle();
    expect(app.open).toHaveBeenCalled();
    expect(launcher()?.hidden).toBe(true);
    contexts[0]?.restoreFocus();
    expect(launcher()?.hidden).toBe(false);
  });

  it('open({prefill}) and close() reach the app; events reach listeners', async () => {
    const { app, importApp, contexts } = fakeApp();
    const api = boot(script(), importApp);
    const started = vi.fn();
    api.on('session_started', started);
    api.on('nope' as 'ready', vi.fn())();
    api.open({ prefill: { name: 'Priya' } });
    await settle();
    expect(app.open).toHaveBeenCalledWith({ name: 'Priya' });
    api.close();
    await settle();
    expect(app.close).toHaveBeenCalled();
    contexts[0]?.emit('session_started', { session_id: 's' });
    expect(started).toHaveBeenCalledWith({ session_id: 's' });
  });

  it('opens on load with ?demo=open or data-open', async () => {
    history.replaceState(null, '', '/?demo=open');
    const first = fakeApp();
    boot(script(), first.importApp);
    await settle();
    expect(first.app.open).toHaveBeenCalled();
    history.replaceState(null, '', '/');
    const second = fakeApp();
    boot(script({ linkToken: 'link-token-123', open: 'true', mode: 'fullscreen' }), second.importApp);
    await settle();
    expect(second.app.open).toHaveBeenCalled();
  });

  it('reports a bad config instead of loading', async () => {
    const { importApp } = fakeApp();
    const api = boot(script({ app: APP }), importApp);
    const errors = vi.fn();
    api.on('error', errors);
    api.open();
    launcher()?.dispatchEvent(new Event('pointerenter'));
    expect(errors).toHaveBeenCalledWith({ code: 'config', problems: ['data-key and data-app are required'] });
    expect(importApp).not.toHaveBeenCalled();
  });

  it('a failed download shows the launcher again and can be retried', async () => {
    const importApp = vi.fn<ImportApp>(async () => {
      throw new Error('offline');
    });
    const api = boot(script(), importApp);
    const errors = vi.fn();
    api.on('error', errors);
    api.open();
    await settle();
    expect(errors).toHaveBeenCalledWith({ code: 'load_failed' });
    expect(launcher()?.hidden).toBe(false);
    api.open();
    await settle();
    expect(importApp).toHaveBeenCalledTimes(2);
  });
});

describe('findScript', () => {
  it('finds the widget script when currentScript is not set', () => {
    const element = script();
    document.body.append(element);
    expect(findScript(document)).toBe(element);
  });
});
