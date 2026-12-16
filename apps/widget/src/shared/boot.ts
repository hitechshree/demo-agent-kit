// Loader logic: host element with a closed shadow root, launcher, `window.DemoAgent`, lazy app load.
import type { MountContext, WidgetApp } from '../app/index.ts';
import { configProblems, parseConfig, wantsOpen, type WidgetConfig } from './config.ts';
import { Emitter, isWidgetEvent, type WidgetEventName, type WidgetListener } from './events.ts';
import { createLauncher, LAUNCHER_CSS } from './launcher.ts';

export const HOST_TAG = 'demo-agent-widget';

/**
 * `closed` in production builds (06-frontend.md 1.2). Only the E2E build and unit tests use `open`, because
 * Playwright and DOM tests cannot reach into a closed shadow root (vite.config.ts `define`).
 */
declare const __DA_SHADOW_MODE__: ShadowRootMode;
export const VERSION = '1';

export interface OpenOptions {
  readonly prefill?: unknown;
}

export interface DemoAgentApi {
  readonly version: string;
  open(options?: OpenOptions): void;
  close(): void;
  on(event: WidgetEventName, listener: WidgetListener): () => void;
}

interface AppModule {
  mount(context: MountContext): WidgetApp;
}

export type ImportApp = (url: string) => Promise<AppModule>;

const importFromUrl: ImportApp = (url) => import(/* @vite-ignore */ url) as Promise<AppModule>;

/** The embedding <script>: currentScript for the classic async tag, a lookup for module scripts (dev server). */
export function findScript(doc: Document): HTMLScriptElement | null {
  const current = doc.currentScript;
  if (current instanceof HTMLScriptElement) return current;
  return doc.querySelector<HTMLScriptElement>('script[src*="widget.js"]');
}

export function boot(script: HTMLScriptElement | null, importApp: ImportApp = importFromUrl): DemoAgentApi {
  const config: WidgetConfig = parseConfig({ ...(script?.dataset ?? {}) }, script?.src ?? '');
  const emitter = new Emitter();
  const host = document.createElement(HOST_TAG);
  host.setAttribute('data-theme', config.theme);
  const root = host.attachShadow({ mode: __DA_SHADOW_MODE__ });
  const style = document.createElement('style');
  style.textContent = LAUNCHER_CSS;
  const launcher = createLauncher(config);
  root.append(style, launcher);

  let app: Promise<WidgetApp> | null = null;
  const emit = (event: WidgetEventName, detail: Readonly<Record<string, unknown>>): void => emitter.emit(event, detail);
  const restoreFocus = (): void => {
    launcher.hidden = false;
    launcher.focus();
  };
  const load = (): Promise<WidgetApp> => {
    app ??= importApp(config.appUrl).then((module) => module.mount({ root, config, emit, restoreFocus }));
    app.catch(() => {
      app = null; // a failed download can be retried by the next open()
    });
    return app;
  };

  const api: DemoAgentApi = Object.freeze({
    version: VERSION,
    open(options: OpenOptions = {}): void {
      const problems = configProblems(config);
      if (problems.length > 0) {
        emit('error', { code: 'config', problems });
        return;
      }
      launcher.hidden = true;
      load().then(
        (loaded) => loaded.open(options.prefill),
        () => {
          launcher.hidden = false;
          emit('error', { code: 'load_failed' });
        },
      );
    },
    close(): void {
      void app?.then((loaded) => loaded.close());
    },
    on(event: WidgetEventName, listener: WidgetListener): () => void {
      if (!isWidgetEvent(event) || typeof listener !== 'function') return () => undefined;
      return emitter.on(event, listener);
    },
  });

  const preload = (): void => {
    if (configProblems(config).length === 0) void load().catch(() => undefined);
  };
  launcher.addEventListener('pointerenter', preload, { once: true });
  launcher.addEventListener('focus', preload, { once: true });
  launcher.addEventListener('click', () => api.open());

  const attach = (): void => {
    document.body.append(host);
    emit('ready', { version: VERSION });
    if (config.openOnLoad || wantsOpen(location.search)) api.open();
  };
  if (document.body) queueMicrotask(attach);
  else document.addEventListener('DOMContentLoaded', attach, { once: true });
  return api;
}
