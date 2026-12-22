// DOM view of the stage page. Builds its own elements so the production page and the test harness share them.
import type { ProductTrack, StageView } from './app.ts';
import { avatarInitial, pausedText, slideCounterText, type StageState } from './state.ts';

function el<K extends keyof HTMLElementTagNameMap>(
  doc: Document,
  tag: K,
  id: string,
  parent: HTMLElement,
): HTMLElementTagNameMap[K] {
  const element = doc.createElement(tag);
  element.id = id;
  element.dataset['testid'] = id;
  parent.append(element);
  return element;
}

export class DomStageView implements StageView {
  readonly video: HTMLVideoElement;
  private readonly slide: HTMLImageElement;
  private readonly slideNext: HTMLImageElement;
  private readonly slideCounter: HTMLDivElement;
  private slideFailed = false;
  private readonly status: HTMLDivElement;
  private readonly avatar: HTMLDivElement;
  private readonly name: HTMLDivElement;
  private readonly paused: HTMLDivElement;
  private readonly captions: HTMLDivElement;

  private readonly doc: Document;

  constructor(doc: Document) {
    this.doc = doc;
    const body = doc.body;
    this.video = el(doc, 'video', 'product', body);
    this.video.autoplay = true;
    this.video.muted = true; // the agent's voice plays through separate audio elements
    this.video.playsInline = true;
    this.slide = el(doc, 'img', 'slide', body);
    this.slide.alt = '';
    this.slide.hidden = true;
    // A slide image that fails to load shows the product instead of a broken frame in the meeting.
    this.slide.addEventListener('error', () => {
      this.slideFailed = true;
      this.slide.hidden = true;
      this.video.hidden = false;
    });
    this.slide.addEventListener('load', () => {
      this.slideFailed = false;
    });
    this.slideNext = el(doc, 'img', 'slide-next', body);
    this.slideNext.alt = '';
    this.slideNext.hidden = true; // preload only, never shown
    this.slideCounter = el(doc, 'div', 'slide-counter', body);
    this.slideCounter.hidden = true;
    this.status = el(doc, 'div', 'status', body);
    this.status.setAttribute('role', 'status');
    const persona = el(doc, 'div', 'persona', body);
    this.avatar = el(doc, 'div', 'avatar', persona);
    this.avatar.setAttribute('aria-hidden', 'true');
    const text = el(doc, 'div', 'persona-text', persona);
    this.name = el(doc, 'div', 'persona-name', text);
    el(doc, 'div', 'persona-badge', text).textContent = 'AI assistant';
    this.paused = el(doc, 'div', 'paused', body);
    this.captions = el(doc, 'div', 'captions', body);
    this.captions.setAttribute('aria-live', 'polite');
  }

  render(state: StageState): void {
    this.status.textContent = state.status;
    this.status.hidden = state.status.length === 0;
    this.name.textContent = state.personaName;
    this.avatar.textContent = avatarInitial(state.personaName);
    this.avatar.classList.toggle('speaking', state.speaking);
    this.paused.hidden = state.presence !== 'paused';
    this.paused.textContent = pausedText(state.personaName);
    this.renderSlide(state);
    this.captions.hidden = !state.captionsEnabled;
    this.doc.body.classList.toggle('captions-on', state.captionsEnabled);
    this.captions.replaceChildren(
      ...state.captions.map((line) => {
        const div = this.doc.createElement('div');
        div.className = 'line';
        div.textContent = line.text; // textContent only: captions are never parsed as HTML
        return div;
      }),
    );
  }

  private renderSlide(state: StageState): void {
    const slide = state.slide;
    if (slide !== null && this.slide.src !== slide.url) {
      this.slideFailed = false;
      this.slide.src = slide.url;
    }
    const showSlide = slide !== null && !this.slideFailed;
    this.video.hidden = showSlide; // slide mode: full-frame slide, product hidden
    this.slide.hidden = !showSlide;
    const counter = showSlide ? slideCounterText(slide) : '';
    this.slideCounter.textContent = counter;
    this.slideCounter.hidden = counter.length === 0;
    const next = slide?.nextUrl ?? null;
    if (next !== null && this.slideNext.src !== next) this.slideNext.src = next;
  }

  showProduct(track: ProductTrack, onFrame: () => boolean): void {
    track.attach(this.video);
    // requestVideoFrameCallback fires when a frame is actually presented; 'playing' is the backstop.
    const next = (): void => {
      if (!onFrame()) this.video.requestVideoFrameCallback(next);
    };
    this.video.requestVideoFrameCallback(next);
    this.video.addEventListener('playing', () => void onFrame(), { once: true });
  }
}
