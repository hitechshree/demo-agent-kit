// Stage page controller: wires a StageRoom (LiveKit or a fake) to a StageView. No DOM and no LiveKit here, so the
// behaviour (stage_ready, captions, stage commands) is unit-tested with fakes.
import {
  CAPTIONS_TOPIC,
  CaptionIds,
  parseCaptionMessage,
  parseStageMessage,
  STAGE_TOPIC,
  stageReadyMessage,
  type Caption,
} from './stage.ts';
import { initialState, reduce, type StageEvent, type StageState } from './state.ts';

export const READY_ATTEMPTS = 3;
export const READY_RETRY_MS = 1000;

/** The agent's `product` video track; attaching it starts frames in the view's video element. */
export interface ProductTrack {
  attach(video: HTMLVideoElement): void;
}

/** Everything the page reacts to. The room adapter already drops anything not sent by the agent participant. */
export interface StageRoomHandlers {
  productVideo(track: ProductTrack): void;
  data(topic: string, payload: Uint8Array, speaker: string): void;
  caption(caption: Caption): void;
  speaking(speaking: boolean): void;
  agentName(name: string): void;
  audioBlocked(): void;
  disconnected(): void;
}

export interface StageRoom {
  listen(handlers: StageRoomHandlers): void;
  connect(): Promise<void>;
  /** Resolves false when the browser blocks audio playback. */
  startAudio(): Promise<boolean>;
  publish(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void>;
}

export interface StageView {
  render(state: StageState): void;
  /** Attaches the track; calls `onFrame` for each presented frame until it returns true. */
  showProduct(track: ProductTrack, onFrame: () => boolean): void;
}

export interface StageClock {
  /** Milliseconds since navigation start (performance.now()). */
  now(): number;
  sleep(ms: number): Promise<void>;
}

export interface StageOptions {
  readonly captions: boolean;
  readonly pageOrigin: string;
  readonly clock: StageClock;
}

type ReadyState = 'waiting' | 'sending' | 'sent';

export class StageApp {
  private current: StageState;
  private readyState: ReadyState = 'waiting';
  private readonly captionIds = new CaptionIds();

  private readonly room: StageRoom;
  private readonly view: StageView;
  private readonly options: StageOptions;

  constructor(room: StageRoom, view: StageView, options: StageOptions) {
    this.room = room;
    this.view = view;
    this.options = options;
    this.current = initialState(options.captions);
  }

  get state(): StageState {
    return this.current;
  }

  get ready(): boolean {
    return this.readyState === 'sent';
  }

  async start(): Promise<void> {
    this.view.render(this.current);
    this.room.listen({
      productVideo: (track) => this.view.showProduct(track, () => this.onFrame()),
      data: (topic, payload, speaker) => this.onData(topic, payload, speaker),
      caption: (caption) => this.dispatch({ type: 'caption', caption }),
      speaking: (speaking) => this.dispatch({ type: 'speaking', speaking }),
      agentName: (name) => this.dispatch({ type: 'agent_name', name }),
      audioBlocked: () => void this.startAudio(),
      disconnected: () => this.setStatus('Disconnected'),
    });
    try {
      await this.room.connect();
    } catch {
      this.setStatus('Stage could not connect');
      return;
    }
    if (!this.ready) this.setStatus('Waiting for the product...');
    await this.startAudio();
  }

  private dispatch(event: StageEvent): void {
    this.current = reduce(this.current, event);
    this.view.render(this.current);
  }

  private setStatus(text: string): void {
    this.dispatch({ type: 'status', text });
  }

  private async startAudio(): Promise<void> {
    if (!(await this.room.startAudio())) this.setStatus('Audio blocked');
  }

  private onFrame(): boolean {
    void this.sendReady();
    return this.readyState === 'sent';
  }

  private onData(topic: string, payload: Uint8Array, speaker: string): void {
    if (topic === STAGE_TOPIC) {
      const message = parseStageMessage(payload, this.options.pageOrigin);
      if (message !== null) this.dispatch({ type: 'message', message });
      return;
    }
    if (topic !== CAPTIONS_TOPIC) return;
    const caption = parseCaptionMessage(payload, '');
    if (caption === null) return;
    const withId = caption.id === '' ? { ...caption, id: this.captionIds.next(speaker, caption.final) } : caption;
    this.dispatch({ type: 'caption', caption: withId });
  }

  /** Posts stage_ready once, retrying a failed publish; the worker waits for it before speaking. */
  private async sendReady(): Promise<void> {
    if (this.readyState !== 'waiting') return;
    this.readyState = 'sending';
    // first_frame_ms counts from navigation start, the "load" the 2 s render budget is measured against.
    const message = stageReadyMessage(this.options.clock.now(), 0);
    for (let attempt = 1; attempt <= READY_ATTEMPTS; attempt += 1) {
      try {
        await this.room.publish(STAGE_TOPIC, message);
        this.readyState = 'sent';
        this.setStatus('');
        return;
      } catch {
        if (attempt < READY_ATTEMPTS) await this.options.clock.sleep(READY_RETRY_MS);
      }
    }
    this.readyState = 'waiting'; // the next presented frame tries again
    this.setStatus('Stage not ready');
  }
}
