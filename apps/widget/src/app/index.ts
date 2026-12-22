// widget-app.js: loaded by the loader on first hover/focus of the launcher or on open(). livekit-client is split
// further into its own chunk and only fetched when a demo starts.
import type { WidgetConfig } from '../shared/config.ts';
import type { WidgetEventName } from '../shared/events.ts';
import { httpSessionApi } from './api.ts';
import type { CaptchaRender } from './captcha.ts';
import { WidgetController, type ControllerDeps } from './controller.ts';
import { visitorId } from './storage.ts';
import { APP_CSS } from './styles.ts';
import type { TransportFactory } from './transport.ts';
import { WidgetView } from './view.ts';

export interface MountContext {
  readonly root: ShadowRoot;
  readonly config: WidgetConfig;
  readonly emit: (event: WidgetEventName, detail: Readonly<Record<string, unknown>>) => void;
  readonly restoreFocus: () => void;
}

export interface WidgetApp {
  open(prefill?: unknown): void;
  close(): void;
}

export const MIC_CONSTRAINTS: MediaTrackConstraints = {
  echoCancellation: true,
  noiseSuppression: true,
  autoGainControl: true,
};

export async function getMicrophone(): Promise<MediaStreamTrack> {
  const stream = await navigator.mediaDevices.getUserMedia({ audio: MIC_CONSTRAINTS, video: false });
  const [track] = stream.getAudioTracks();
  if (!track) throw new Error('no audio track');
  return track;
}

/** The CAPTCHA chunk (and the provider's script) is fetched only after a 429 captcha_required (ADR 0045). */
export const loadCaptcha = async (provider: string): Promise<CaptchaRender | null> => {
  const module = await import('./captcha.ts');
  return module.captchaProvider(provider);
};

/** The transport module is replaced by the fake in the E2E build (vite.config.ts, mode e2e-app). */
export const createTransport: TransportFactory = async () => {
  const module = await import('./livekit-transport.ts');
  return new module.LiveKitTransport();
};

export function mount(context: MountContext, overrides: Partial<ControllerDeps> = {}): WidgetApp {
  const style = document.createElement('style');
  style.textContent = APP_CSS;
  context.root.append(style);
  let view: WidgetView | null = null;
  const controller = new WidgetController({
    config: context.config,
    api: httpSessionApi(context.config),
    createTransport,
    loadCaptcha,
    getMic: getMicrophone,
    emit: context.emit,
    visitorId: () => visitorId(),
    pageUrl: () => location.href,
    onChange: (state) => view?.render(state),
    ...overrides,
  });
  view = new WidgetView(context.root, context.config, controller, context.restoreFocus);
  document.addEventListener('visibilitychange', () => controller.setVisible(document.visibilityState !== 'hidden'));
  return {
    open: (prefill?: unknown) => controller.open(prefill),
    close: () => controller.close(),
  };
}
