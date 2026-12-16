// Stage page view state and its reducer: pure, so the layout rules are unit-tested under `node --test`.
import { addCaption, MAX_PERSONA_NAME_CHARS, type Caption, type PresenceState, type StageMessage } from './stage.ts';

export const DEFAULT_PERSONA_NAME = 'Assistant';

export interface SlideView {
  readonly deckId: string;
  readonly index: number;
  readonly url: string;
  readonly count: number | null;
  readonly nextUrl: string | null;
}

export interface StageState {
  /** Short status shown top-left; empty hides it. Never error details: the page is visible in the meeting. */
  readonly status: string;
  readonly captionsEnabled: boolean;
  readonly captions: readonly Caption[];
  readonly personaName: string;
  /** True once a `persona` message set the name; the LiveKit participant name is only a fallback. */
  readonly personaFromAgent: boolean;
  readonly speaking: boolean;
  readonly presence: PresenceState;
  /** Slide mode when set; null shows the product video. */
  readonly slide: SlideView | null;
}

export type StageEvent =
  | { readonly type: 'status'; readonly text: string }
  | { readonly type: 'caption'; readonly caption: Caption }
  | { readonly type: 'message'; readonly message: StageMessage }
  | { readonly type: 'speaking'; readonly speaking: boolean }
  | { readonly type: 'agent_name'; readonly name: string };

export function initialState(captionsEnabled: boolean): StageState {
  return {
    status: 'Connecting...',
    captionsEnabled,
    captions: [],
    personaName: DEFAULT_PERSONA_NAME,
    personaFromAgent: false,
    speaking: false,
    presence: 'active',
    slide: null,
  };
}

function applyMessage(state: StageState, message: StageMessage): StageState {
  switch (message.kind) {
    case 'persona':
      return { ...state, personaName: message.name, personaFromAgent: true };
    case 'presence':
      return { ...state, presence: message.state };
    case 'slide':
      return {
        ...state,
        slide: {
          deckId: message.deckId,
          index: message.index,
          url: message.url,
          count: message.count,
          nextUrl: message.nextUrl,
        },
      };
    case 'product':
      return { ...state, slide: null };
  }
}

export function reduce(state: StageState, event: StageEvent): StageState {
  switch (event.type) {
    case 'status':
      return { ...state, status: event.text };
    case 'caption':
      return { ...state, captions: addCaption(state.captions, event.caption) };
    case 'message':
      return applyMessage(state, event.message);
    case 'speaking':
      return { ...state, speaking: event.speaking };
    case 'agent_name': {
      const name = event.name.trim().slice(0, MAX_PERSONA_NAME_CHARS);
      if (state.personaFromAgent || name.length === 0) return state;
      return { ...state, personaName: name };
    }
  }
}

/** Pill text in paused mode (06-frontend.md section 2). */
export function pausedText(name: string): string {
  return `Paused - say '${name}, resume'`;
}

/** Slide counter in slide mode, "3 / 12"; empty when the deck size is unknown (ADR 0032). */
export function slideCounterText(slide: SlideView | null): string {
  return slide === null || slide.count === null ? '' : `${slide.index + 1} / ${slide.count}`;
}

/** Avatar letter: the first letter of the persona name. */
export function avatarInitial(name: string): string {
  return (Array.from(name.trim())[0] ?? '?').toUpperCase();
}
