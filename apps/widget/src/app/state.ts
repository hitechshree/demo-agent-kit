// Widget view state (06-frontend.md section 1.3). Immutable: the controller replaces it, the view renders it.
import type { Persona } from './api.ts';
import type { CaptchaChallenge } from './captcha.ts';
import type { Caption } from './messages.ts';

export type Phase = 'idle' | 'intro' | 'connecting' | 'captcha' | 'live' | 'paused_no_mic' | 'ended' | 'error';
export type StartMode = 'voice' | 'chat';

export interface ViewState {
  readonly phase: Phase;
  readonly mode: StartMode;
  readonly language: string;
  readonly persona: Persona | null;
  readonly sessionId: string;
  readonly captions: readonly Caption[];
  readonly micOn: boolean;
  readonly agentSpeaking: boolean;
  readonly reconnecting: boolean;
  readonly recording: boolean;
  readonly bookingUrl: string;
  readonly leadForm: boolean;
  readonly summary: string;
  readonly errorMessage: string;
  readonly elapsedS: number;
  readonly maxMinutes: number;
  readonly confirmingEnd: boolean;
  readonly videoTrack: MediaStreamTrack | null;
  readonly audioTrack: MediaStreamTrack | null;
  /** The CAPTCHA to show in phase `captcha` (ADR 0045). */
  readonly captcha: CaptchaChallenge | null;
  /** The previous token was rejected: the captcha step says so. */
  readonly captchaRetry: boolean;
}

export function initialState(language: string, bookingUrl: string): ViewState {
  return {
    phase: 'idle',
    mode: 'voice',
    language,
    persona: null,
    sessionId: '',
    captions: [],
    micOn: false,
    agentSpeaking: false,
    reconnecting: false,
    recording: false,
    bookingUrl,
    leadForm: false,
    summary: '',
    errorMessage: '',
    elapsedS: 0,
    maxMinutes: 30,
    confirmingEnd: false,
    videoTrack: null,
    audioTrack: null,
    captcha: null,
    captchaRetry: false,
  };
}

export const isLive = (phase: Phase): boolean => phase === 'live' || phase === 'paused_no_mic';
export const isOpen = (phase: Phase): boolean => phase !== 'idle';

/** `mm:ss / mm:ss` for the top bar timer. */
export function formatTimer(elapsedS: number, maxMinutes: number): string {
  const mmss = (total: number): string => {
    const s = Math.max(0, Math.floor(total));
    return `${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`;
  };
  return `${mmss(elapsedS)} / ${mmss(maxMinutes * 60)}`;
}
