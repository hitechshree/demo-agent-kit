// Fake room for the Playwright E2E build only (vite mode e2e-app aliases ./livekit-transport.ts to this file).
// WebRTC is blocked on the build machine, so this stands in for the worker: a canvas "product" video track,
// greeting captions, a reply to every chat message, and a voice reply when the (fake) microphone carries sound.
import type { Transport, TransportEvent } from '../src/app/transport.ts';

interface FakeLog {
  readonly sent: { topic: string; text: string }[];
  micPublished: boolean;
  micEnabled: boolean;
}

declare global {
  interface Window {
    __daFake?: FakeLog;
  }
}

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const VOICE_RMS = 0.01;
const VOICE_POLLS = 3;

function json(value: unknown): Uint8Array {
  return encoder.encode(JSON.stringify(value));
}

export class LiveKitTransport implements Transport {
  private onEvent: (event: TransportEvent) => void = () => undefined;
  private readonly timers: ReturnType<typeof setInterval>[] = [];
  private audio: AudioContext | null = null;
  private readonly log: FakeLog = { sent: [], micPublished: false, micEnabled: false };

  async connect(url: string, token: string, onEvent: (event: TransportEvent) => void): Promise<void> {
    if (!url.startsWith('ws') || token !== 'fake-visitor-token') throw new Error('fake room: bad url or token');
    window.__daFake = this.log;
    this.onEvent = onEvent;
    await new Promise((resolve) => setTimeout(resolve, 150));
    onEvent({ type: 'video', track: this.productTrack() });
    this.agent('captions', { speaker: 'agent', text: 'Hi, I am Ava. Ask me anything about the product.', final: true });
  }

  async publishMic(track: MediaStreamTrack): Promise<void> {
    this.log.micPublished = true;
    this.log.micEnabled = true;
    this.audio = new AudioContext();
    await this.audio.resume();
    const analyser = this.audio.createAnalyser();
    this.audio.createMediaStreamSource(new MediaStream([track])).connect(analyser);
    const samples = new Float32Array(analyser.fftSize);
    let loud = 0;
    let replied = false;
    this.timers.push(
      setInterval(() => {
        analyser.getFloatTimeDomainData(samples);
        const rms = Math.sqrt(samples.reduce((sum, s) => sum + s * s, 0) / samples.length);
        loud = rms > VOICE_RMS && this.log.micEnabled ? loud + 1 : 0;
        if (loud >= VOICE_POLLS && !replied) {
          replied = true;
          this.agent('captions', { speaker: 'visitor', text: 'Show me the dashboard', final: true });
          this.onEvent({ type: 'speaking', speaking: true });
          this.agent('captions', { speaker: 'agent', text: 'I heard you. Here is the dashboard.', final: true });
          setTimeout(() => this.onEvent({ type: 'speaking', speaking: false }), 500);
        }
      }, 100),
    );
  }

  async setMicEnabled(enabled: boolean): Promise<void> {
    this.log.micEnabled = enabled;
  }

  async send(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void> {
    const text = decoder.decode(payload);
    this.log.sent.push({ topic, text });
    if (topic !== 'chat') return;
    const command = text.trim().toLowerCase();
    if (command === 'book') this.agent('ui', { type: 'show_booking', url: 'https://booking.example.test/demo' });
    else if (command === 'lead') this.agent('ui', { type: 'lead_form' });
    else if (command === 'record') this.agent('ui', { type: 'recording', active: true });
    else if (command === 'bye') this.agent('ui', { type: 'end', summary: 'We looked at the dashboard and reports.' });
    else if (command === 'drop') this.drop();
    else this.agent('chat', { text: `You asked: ${text}` });
  }

  async disconnect(): Promise<void> {
    for (const timer of this.timers) clearInterval(timer);
    await this.audio?.close().catch(() => undefined);
  }

  private drop(): void {
    this.onEvent({ type: 'connection', state: 'reconnecting' });
    setTimeout(() => this.onEvent({ type: 'connection', state: 'reconnected' }), 2500);
  }

  private agent(topic: string, value: unknown): void {
    setTimeout(() => this.onEvent({ type: 'data', topic, payload: json(value) }), 50);
  }

  private productTrack(): MediaStreamTrack {
    const canvas = document.createElement('canvas');
    canvas.width = 640;
    canvas.height = 400;
    const context = canvas.getContext('2d');
    let frame = 0;
    const draw = (): void => {
      if (!context) return;
      context.fillStyle = '#eef2f7';
      context.fillRect(0, 0, 640, 400);
      context.fillStyle = '#14171a';
      context.font = '28px sans-serif';
      context.fillText(`Fixture app dashboard (frame ${frame++})`, 40, 200);
    };
    draw();
    this.timers.push(setInterval(draw, 100));
    const [track] = canvas.captureStream(10).getVideoTracks();
    if (!track) throw new Error('fake room: no canvas track');
    return track;
  }
}
