// Session flow for the widget (06-frontend.md 1.3-1.4): create the session, join the room, mic, data topics,
// reconnect, end. No DOM here; the view renders ViewState and calls these methods.
import { cleanPrefill, type Prefill, type WidgetConfig } from '../shared/config.ts';
import type { WidgetEventName } from '../shared/events.ts';
import { ApiError, type SessionApi } from './api.ts';
import type { CaptchaChallenge, CaptchaHandle, CaptchaRender } from './captcha.ts';
import {
  addCaption,
  encodeChat,
  encodeTelemetry,
  parseCaption,
  parseChat,
  parseUi,
  TOPIC,
  type Caption,
  type Telemetry,
  type UiMessage,
} from './messages.ts';
import { initialState, isLive, type StartMode, type ViewState } from './state.ts';
import type { Transport, TransportEvent, TransportFactory } from './transport.ts';

export const CONNECT_TIMEOUT_MS = 10_000;
export const RECONNECT_NOTICE_MS = 1_000;
export const RECONNECT_GIVE_UP_MS = 30_000;
export const HUMAN_REQUEST = "I'd like to talk to a human.";

export type EndReason = 'visitor_ended' | 'agent_ended' | 'disconnected' | 'agent_left' | 'closed';

export interface ControllerDeps {
  readonly config: WidgetConfig;
  readonly api: SessionApi;
  readonly createTransport: TransportFactory;
  /** getUserMedia for one audio track; rejects when the visitor (or the browser) denies the mic. */
  readonly getMic: () => Promise<MediaStreamTrack>;
  readonly emit: (event: WidgetEventName, detail: Readonly<Record<string, unknown>>) => void;
  readonly visitorId: () => string;
  readonly pageUrl: () => string;
  readonly onChange: (state: ViewState) => void;
  /** Loads the CAPTCHA renderer for a provider (a lazy chunk); null when the widget cannot show it. */
  readonly loadCaptcha?: (provider: string) => Promise<CaptchaRender | null>;
}

const ERROR_TEXT: Record<string, string> = {
  no_capacity: 'All our demo agents are busy right now. Please try again in a moment.',
  rate_limited: 'Too many demos were started from here. Please try again a little later.',
  rejected: 'This demo is not available on this page right now.',
  timeout: 'The demo took too long to open.',
  captcha: 'The security check could not be completed. Please try again later.',
  default: 'Something went wrong while opening the demo.',
};

export class WidgetController {
  private state: ViewState;
  private prefill: Prefill = {};
  private transport: Transport | null = null;
  private mic: MediaStreamTrack | null = null;
  private attempt = 0;
  private abort: AbortController | null = null;
  private connectTimer: ReturnType<typeof setTimeout> | undefined;
  private noticeTimer: ReturnType<typeof setTimeout> | undefined;
  private giveUpTimer: ReturnType<typeof setTimeout> | undefined;
  private clock: ReturnType<typeof setInterval> | undefined;
  private captchaHandle: CaptchaHandle | null = null;

  private readonly deps: ControllerDeps;

  constructor(deps: ControllerDeps) {
    this.deps = deps;
    this.state = initialState(deps.config.language, deps.config.bookingUrl);
  }

  get current(): ViewState {
    return this.state;
  }

  open(prefill?: unknown): void {
    if (prefill !== undefined) this.prefill = cleanPrefill(prefill);
    if (this.state.phase === 'idle') this.update({ phase: 'intro' });
    this.deps.emit('opened', {});
  }

  /** Close button or Esc: a live demo asks for confirmation first. */
  requestClose(): void {
    if (isLive(this.state.phase)) this.update({ confirmingEnd: true });
    else this.close();
  }

  cancelClose(): void {
    this.update({ confirmingEnd: false });
  }

  close(): void {
    this.removeCaptcha();
    if (isLive(this.state.phase) || this.state.phase === 'connecting') this.finish('closed', '');
    this.update({ phase: 'idle', confirmingEnd: false });
  }

  setLanguage(language: string): void {
    this.update({ language });
    if (isLive(this.state.phase)) this.telemetry({ type: 'language', language });
  }

  restart(): void {
    this.update({ phase: 'intro', captions: [], summary: '', errorMessage: '', leadForm: false, recording: false });
  }

  retry(): void {
    void this.start(this.state.mode);
  }

  async start(mode: StartMode, captchaToken?: string): Promise<void> {
    if (this.state.phase === 'connecting' || isLive(this.state.phase)) return;
    this.removeCaptcha();
    const attempt = ++this.attempt;
    this.abort = new AbortController();
    // Ask for the mic inside the click that started the demo, in parallel with the session request.
    const micRequest = mode === 'voice' ? this.deps.getMic().then((t) => t, () => null) : Promise.resolve(null);
    this.update({ ...initialState(this.state.language, this.deps.config.bookingUrl), phase: 'connecting', mode });
    this.connectTimer = setTimeout(() => this.fail(attempt, 'timeout'), CONNECT_TIMEOUT_MS);
    try {
      const session = await this.deps.api(
        {
          language: this.state.language,
          prefill: this.prefill,
          pageUrl: this.deps.pageUrl(),
          ...(captchaToken ? { captchaToken } : {}),
        },
        this.abort.signal,
      );
      if (attempt !== this.attempt) {
        // Closed (or timed out) while the session request was in flight: release the microphone.
        (await micRequest)?.stop();
        return;
      }
      this.update({ sessionId: session.sessionId, persona: session.persona, maxMinutes: session.maxMinutes });
      const transport = await this.deps.createTransport();
      if (attempt !== this.attempt) throw new Error('stale attempt');
      this.transport = transport;
      await transport.connect(session.livekitUrl, session.token, (event) => this.onEvent(attempt, event));
      if (attempt !== this.attempt) {
        (await micRequest)?.stop();
        await transport.disconnect();
        return;
      }
      clearTimeout(this.connectTimer);
      this.goLive();
      await this.attachMic(mode, await micRequest);
    } catch (error) {
      (await micRequest)?.stop();
      if (error instanceof ApiError && error.challenge && error.challenge.provider !== 'none') {
        this.askCaptcha(attempt, error.challenge, captchaToken !== undefined);
        return;
      }
      this.fail(attempt, error instanceof ApiError ? (error.kind === 'captcha_required' ? 'rate_limited' : error.kind) : 'default');
    }
  }

  /**
   * Called by the view with the captcha container once the captcha step is shown: loads the provider chunk and its
   * script, renders the challenge, and retries the start with the token.
   */
  async mountCaptcha(container: HTMLElement): Promise<void> {
    const challenge = this.state.captcha;
    if (this.state.phase !== 'captcha' || challenge === null) return;
    const attempt = this.attempt;
    const failed = (): void => {
      if (attempt === this.attempt && this.state.phase === 'captcha') this.captchaFailed();
    };
    try {
      const render = await (this.deps.loadCaptcha?.(challenge.provider) ?? Promise.resolve(null));
      if (attempt !== this.attempt || this.state.phase !== 'captcha') return;
      if (render === null) {
        failed();
        return;
      }
      const handle = await render(container, challenge.siteKey, {
        onToken: (token) => {
          if (attempt === this.attempt && this.state.phase === 'captcha') void this.start(this.state.mode, token);
        },
        onError: failed,
      });
      if (attempt !== this.attempt || this.state.phase !== 'captcha') handle.remove();
      else this.captchaHandle = handle;
    } catch {
      failed();
    }
  }

  private askCaptcha(attempt: number, challenge: CaptchaChallenge, retried: boolean): void {
    if (attempt !== this.attempt || this.state.phase !== 'connecting') return;
    this.attempt += 1;
    this.abort?.abort();
    this.teardown();
    this.update({ phase: 'captcha', captcha: challenge, captchaRetry: retried });
    this.deps.emit('error', { code: 'captcha_required' });
  }

  private captchaFailed(): void {
    this.removeCaptcha();
    this.update({ phase: 'error', captcha: null, errorMessage: ERROR_TEXT['captcha'] ?? '' });
    this.deps.emit('error', { code: 'captcha_failed' });
  }

  private removeCaptcha(): void {
    this.captchaHandle?.remove();
    this.captchaHandle = null;
  }

  async sendChat(text: string): Promise<void> {
    const message = text.trim();
    if (!message || !isLive(this.state.phase)) return;
    this.addLine({ speaker: 'you', text: message, final: true, id: '' });
    await this.send(TOPIC.chat, encodeChat(message));
  }

  async talkToHuman(): Promise<void> {
    await this.sendChat(HUMAN_REQUEST);
  }

  async toggleMic(): Promise<void> {
    if (!isLive(this.state.phase)) return;
    if (this.mic === null) {
      await this.attachMic('voice', await this.deps.getMic().then((t) => t, () => null));
      return;
    }
    const enabled = !this.state.micOn;
    this.mic.enabled = enabled;
    await this.transport?.setMicEnabled(enabled).catch(() => undefined);
    this.update({ micOn: enabled });
    this.telemetry({ type: 'mic', enabled, blocked: false });
  }

  submitLead(fields: { name: string; email: string; company: string }): void {
    const lead = cleanPrefill(fields);
    this.telemetry({ type: 'lead', name: lead.name ?? '', email: lead.email ?? '', company: lead.company ?? '' });
    this.update({ leadForm: false });
    this.deps.emit('lead_captured', { session_id: this.state.sessionId });
  }

  dismissLeadForm(): void {
    this.update({ leadForm: false });
  }

  setVisible(visible: boolean): void {
    if (isLive(this.state.phase)) this.telemetry({ type: 'visibility', visible });
  }

  end(): void {
    this.finish('visitor_ended', '');
  }

  /** Booking button: opening the tenant's booking page is reported to the host page. */
  bookingOpened(): void {
    this.deps.emit('booking_made', { session_id: this.state.sessionId, source: 'button' });
  }

  private goLive(): void {
    this.update({ phase: 'live', elapsedS: 0 });
    this.clock = setInterval(() => this.update({ elapsedS: this.state.elapsedS + 1 }), 1000);
    this.deps.emit('session_started', { session_id: this.state.sessionId });
    this.telemetry({ type: 'hello', visitor_id: this.deps.visitorId() });
    this.telemetry({ type: 'visibility', visible: document.visibilityState !== 'hidden' });
  }

  private async attachMic(mode: StartMode, track: MediaStreamTrack | null): Promise<void> {
    if (mode === 'chat') return;
    if (track === null || this.transport === null || !isLive(this.state.phase)) {
      track?.stop();
      if (isLive(this.state.phase)) {
        this.update({ phase: 'paused_no_mic', micOn: false });
        this.telemetry({ type: 'mic', enabled: false, blocked: true });
      }
      return;
    }
    try {
      await this.transport.publishMic(track);
    } catch {
      track.stop();
      this.update({ phase: 'paused_no_mic', micOn: false });
      return;
    }
    this.mic = track;
    this.update({ phase: 'live', micOn: true });
    this.telemetry({ type: 'mic', enabled: true, blocked: false });
  }

  private onEvent(attempt: number, event: TransportEvent): void {
    if (attempt !== this.attempt) return;
    switch (event.type) {
      case 'video':
        this.update({ videoTrack: event.track });
        return;
      case 'audio':
        this.update({ audioTrack: event.track });
        return;
      case 'caption':
        this.addLine(event.caption);
        return;
      case 'speaking':
        this.update({ agentSpeaking: event.speaking });
        return;
      case 'agent_left':
        this.finish('agent_left', '');
        return;
      case 'connection':
        this.onConnection(event.state);
        return;
      case 'data':
        this.onData(event.topic, event.payload);
        return;
    }
  }

  private onConnection(state: 'reconnecting' | 'reconnected' | 'disconnected'): void {
    if (state === 'disconnected') {
      this.finish('disconnected', '');
      return;
    }
    if (state === 'reconnected') {
      this.clearReconnect();
      this.update({ reconnecting: false });
      return;
    }
    if (this.giveUpTimer !== undefined) return;
    this.noticeTimer = setTimeout(() => this.update({ reconnecting: true }), RECONNECT_NOTICE_MS);
    this.giveUpTimer = setTimeout(() => this.finish('disconnected', ''), RECONNECT_GIVE_UP_MS);
  }

  private onData(topic: string, payload: Uint8Array): void {
    if (topic === TOPIC.captions) {
      const caption = parseCaption(payload);
      if (caption) this.addLine(caption);
    } else if (topic === TOPIC.chat) {
      const text = parseChat(payload);
      if (text) this.addLine({ speaker: 'agent', text, final: true, id: '' });
    } else if (topic === TOPIC.ui) {
      const message = parseUi(payload);
      if (message) this.onUi(message);
    }
  }

  private onUi(message: UiMessage): void {
    switch (message.type) {
      case 'show_booking':
        this.update({ bookingUrl: message.url });
        return;
      case 'lead_form':
        this.update({ leadForm: true });
        return;
      case 'recording':
        this.update({ recording: message.active });
        return;
      case 'end':
        this.finish('agent_ended', message.summary);
        return;
      case 'lead_captured':
      case 'booking_made':
        this.deps.emit(message.type, { session_id: this.state.sessionId, source: 'agent' });
        return;
    }
  }

  private addLine(caption: Caption): void {
    this.update({ captions: addCaption(this.state.captions, caption) });
  }

  private fail(attempt: number, kind: string): void {
    if (attempt !== this.attempt || this.state.phase !== 'connecting') return;
    this.attempt += 1;
    this.abort?.abort();
    this.teardown();
    this.update({ phase: 'error', errorMessage: ERROR_TEXT[kind] ?? ERROR_TEXT['default'] ?? '' });
    this.deps.emit('error', { code: kind });
  }

  private finish(reason: EndReason, summary: string): void {
    const wasLive = isLive(this.state.phase);
    if (!wasLive && this.state.phase !== 'connecting') return;
    this.attempt += 1;
    this.abort?.abort();
    this.teardown();
    this.update({
      phase: 'ended',
      summary,
      micOn: false,
      reconnecting: false,
      confirmingEnd: false,
      agentSpeaking: false,
      videoTrack: null,
      audioTrack: null,
    });
    if (wasLive) this.deps.emit('session_ended', { session_id: this.state.sessionId, reason });
  }

  private teardown(): void {
    clearTimeout(this.connectTimer);
    clearInterval(this.clock);
    this.clearReconnect();
    this.mic?.stop();
    this.mic = null;
    const transport = this.transport;
    this.transport = null;
    void transport?.disconnect().catch(() => undefined);
  }

  private clearReconnect(): void {
    clearTimeout(this.noticeTimer);
    clearTimeout(this.giveUpTimer);
    this.noticeTimer = undefined;
    this.giveUpTimer = undefined;
  }

  /** Best effort: a lost data packet must never break the demo, the room reconnects on its own. */
  private async send(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void> {
    await this.transport?.send(topic, payload).catch(() => undefined);
  }

  private telemetry(message: Telemetry): void {
    void this.send(TOPIC.telemetry, encodeTelemetry(message));
  }

  private update(patch: Partial<ViewState>): void {
    this.state = { ...this.state, ...patch };
    this.deps.onChange(this.state);
  }
}
