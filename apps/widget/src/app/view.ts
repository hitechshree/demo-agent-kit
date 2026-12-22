// Renders ViewState into the closed shadow root (06-frontend.md 1.3). One layout per phase group; inside the
// live layout, elements are kept and updated so the video, the text input and focus survive state changes.
import type { WidgetConfig } from '../shared/config.ts';
import type { WidgetController } from './controller.ts';
import { focusables, h, initials, languageName, trapTab } from './dom.ts';
import { formatTimer, type Phase, type ViewState } from './state.ts';

type Layout = 'none' | 'intro' | 'connecting' | 'captcha' | 'live' | 'ended' | 'error';

function layoutOf(phase: Phase): Layout {
  if (phase === 'idle') return 'none';
  if (phase === 'paused_no_mic') return 'live';
  return phase;
}

interface LiveRefs {
  readonly video: HTMLVideoElement;
  readonly audio: HTMLAudioElement;
  readonly avatar: HTMLElement;
  readonly name: HTMLElement;
  readonly captions: HTMLElement;
  readonly micBanner: HTMLElement;
  readonly reconnect: HTMLElement;
  readonly mic: HTMLButtonElement;
  readonly language: HTMLSelectElement;
  readonly booking: HTMLAnchorElement;
  readonly lead: HTMLElement;
  readonly timer: HTMLElement;
  readonly rec: HTMLElement;
}

export class WidgetView {
  private readonly root: ShadowRoot;
  private readonly config: WidgetConfig;
  private readonly actions: WidgetController;
  private readonly restoreFocus: () => void;
  private backdrop: HTMLElement | null = null;
  private modal: HTMLElement | null = null;
  private confirm: HTMLElement | null = null;
  private layout: Layout = 'none';
  private live: LiveRefs | null = null;

  constructor(root: ShadowRoot, config: WidgetConfig, actions: WidgetController, restoreFocus: () => void) {
    this.root = root;
    this.config = config;
    this.actions = actions;
    this.restoreFocus = restoreFocus;
  }

  render(state: ViewState): void {
    const layout = layoutOf(state.phase);
    if (layout !== this.layout) this.switchLayout(layout, state);
    if (layout === 'live' && this.live) this.updateLive(this.live, state);
    this.renderConfirm(state.confirmingEnd);
  }

  private switchLayout(layout: Layout, state: ViewState): void {
    const hadFocus = this.backdrop !== null;
    this.layout = layout;
    this.live = null;
    if (layout === 'none') {
      this.backdrop?.remove();
      this.backdrop = null;
      this.modal = null;
      if (hadFocus) this.restoreFocus();
      return;
    }
    if (!this.backdrop || !this.modal) this.createModal();
    const modal = this.modal;
    if (!modal) return;
    modal.replaceChildren(...this.build(layout, state));
    const target = modal.querySelector<HTMLElement>('[data-autofocus]') ?? focusables(modal)[0];
    target?.focus();
  }

  private createModal(): void {
    const modal = h('div', {
      class: `modal${this.config.mode === 'fullscreen' ? ' fullscreen' : ''}`,
      role: 'dialog',
      'aria-modal': 'true',
      'aria-label': 'Live product demo',
    });
    const backdrop = h('div', { class: 'backdrop', part: 'backdrop' }, modal);
    backdrop.addEventListener('keydown', (event) => {
      if (event.key === 'Escape') {
        event.stopPropagation();
        if (this.actions.current.confirmingEnd) this.actions.cancelClose();
        else this.actions.requestClose();
        return;
      }
      trapTab(event, modal, this.root.activeElement);
    });
    this.root.append(backdrop);
    this.backdrop = backdrop;
    this.modal = modal;
  }

  private build(layout: Exclude<Layout, 'none'>, state: ViewState): Node[] {
    switch (layout) {
      case 'intro':
        return this.intro(state);
      case 'connecting':
        return [this.top('Live demo'), h('div', { class: 'body' }, this.connecting())];
      case 'captcha':
        return [this.top('Quick check'), h('div', { class: 'body' }, this.captcha(state))];
      case 'live':
        return this.liveLayout(state);
      case 'ended':
        return [this.top('Thanks for watching'), h('div', { class: 'body' }, this.ended(state))];
      case 'error':
        return [this.top('Live demo'), h('div', { class: 'body' }, this.error(state))];
    }
  }

  private top(title: string, ...extra: Node[]): HTMLElement {
    const close = h('button', { class: 'icon', type: 'button', 'aria-label': 'Close demo' }, '✕');
    close.addEventListener('click', () => this.actions.requestClose());
    return h('div', { class: 'top' }, h('span', { class: 'title' }, title), ...extra, close);
  }

  private languagePicker(state: ViewState, label: string): HTMLSelectElement {
    const codes = ['auto', ...this.config.languages, ...(state.persona?.languages ?? [])];
    if (state.language !== 'auto') codes.push(state.language);
    const select = h('select', { 'aria-label': label });
    for (const code of [...new Set(codes)]) {
      select.append(h('option', { value: code, selected: code === state.language }, languageName(code)));
    }
    select.addEventListener('change', () => this.actions.setLanguage(select.value));
    return select;
  }

  private intro(state: ViewState): Node[] {
    const voice = h('button', { class: 'primary', type: 'button', 'data-autofocus': true }, 'Start with voice');
    voice.addEventListener('click', () => void this.actions.start('voice'));
    const chat = h('button', { type: 'button' }, 'Chat instead');
    chat.addEventListener('click', () => void this.actions.start('chat'));
    const join = this.config.meetingJoin && !this.config.linkToken ? this.meetingJoinButton() : null;
    const privacy = this.config.privacyUrl
      ? h('a', { href: this.config.privacyUrl, target: '_blank', rel: 'noopener noreferrer' }, 'Privacy notice')
      : null;
    return [
      this.top('Live demo'),
      h(
        'div',
        { class: 'body' },
        h(
          'div',
          { class: 'center' },
          h('div', { class: 'avatar', 'aria-hidden': 'true' }, 'AI'),
          h('h2', {}, `See ${this.config.product} live, with an AI guide`),
          h('p', {}, 'Ask questions out loud or by typing. The assistant shows you the real product as it answers.'),
          h('label', { class: 'row' }, 'Language ', this.languagePicker(state, 'Language')),
          h('div', { class: 'row' }, voice, chat),
          join,
          h(
            'p',
            { class: 'note' },
            'You are talking to an AI assistant. The conversation is processed to answer you and may be shared with our team. ',
            privacy,
          ),
        ),
      ),
    ];
  }

  /** "Join my meeting instead": the small form is loaded only when asked for (ADR 0034). */
  private meetingJoinButton(): HTMLElement {
    const button = h('button', { class: 'link', type: 'button' }, 'Join my meeting instead');
    const slot = h('div', { class: 'meet' }, button);
    button.addEventListener('click', () => {
      void import('./meeting-join.ts').then((m) => slot.replaceChildren(m.meetingJoinForm(this.config)));
    });
    return slot;
  }

  private connecting(): HTMLElement {
    return h(
      'div',
      { class: 'center', role: 'status', 'aria-live': 'polite' },
      h('div', { class: 'spinner', 'aria-hidden': 'true' }),
      h('p', {}, `Opening ${this.config.product}...`),
    );
  }

  /** CAPTCHA step (ADR 0045): the provider renders into `.captcha`; a solved check retries the start. */
  private captcha(state: ViewState): HTMLElement {
    const box = h('div', { class: 'captcha' });
    const cancel = h('button', { type: 'button' }, 'Cancel');
    cancel.addEventListener('click', () => this.actions.close());
    queueMicrotask(() => void this.actions.mountCaptcha(box));
    return h(
      'div',
      { class: 'center', role: 'group', 'aria-label': 'Security check' },
      h('h2', {}, 'One quick check'),
      h('p', {}, 'Several demos were started from your network recently. Please confirm you are a person to continue.'),
      state.captchaRetry ? h('p', { role: 'alert' }, 'That check did not go through. Please try again.') : null,
      box,
      h('div', { class: 'row' }, cancel),
    );
  }

  private bookingButton(url: string): HTMLAnchorElement {
    const link = h('a', { href: url || undefined, target: '_blank', rel: 'noopener noreferrer', class: 'book' }, 'Book a call');
    link.addEventListener('click', () => this.actions.bookingOpened());
    return link;
  }

  private ended(state: ViewState): HTMLElement {
    const restart = h('button', { type: 'button', class: 'primary', 'data-autofocus': true }, 'Restart');
    restart.addEventListener('click', () => this.actions.restart());
    return h(
      'div',
      { class: 'center' },
      h('h2', {}, 'Thanks for taking the demo'),
      state.summary ? h('p', { class: 'summary' }, state.summary) : null,
      h('div', { class: 'row' }, state.bookingUrl ? this.bookingButton(state.bookingUrl) : null, restart),
    );
  }

  private error(state: ViewState): HTMLElement {
    const retry = h('button', { type: 'button', class: 'primary', 'data-autofocus': true }, 'Try again');
    retry.addEventListener('click', () => this.actions.retry());
    return h(
      'div',
      { class: 'center', role: 'alert' },
      h('h2', {}, 'The demo could not start'),
      h('p', {}, state.errorMessage),
      h('div', { class: 'row' }, retry, state.bookingUrl ? this.bookingButton(state.bookingUrl) : null),
    );
  }

  private liveLayout(state: ViewState): Node[] {
    const video = h('video', { autoplay: true, playsinline: true, muted: true, 'aria-label': 'Live product screen' });
    video.muted = true;
    const audio = h('audio', { autoplay: true });
    const avatar = h('div', { class: 'avatar', 'aria-hidden': 'true' });
    const name = h('strong', {});
    const captions = h('div', { class: 'captions', 'aria-live': 'polite', 'aria-label': 'Live captions' });
    const micBanner = h('div', { class: 'banner', role: 'status' }, 'Mic blocked. You can type instead.');
    const reconnect = h('div', { class: 'banner', role: 'status' }, 'Reconnecting...');
    const input = h('input', { type: 'text', 'aria-label': 'Type a message', placeholder: 'Type a question', maxlength: '2000' });
    const send = h('button', { type: 'submit', 'aria-label': 'Send message' }, 'Send');
    const form = h('form', { class: 'chat' }, input, send);
    form.addEventListener('submit', (event) => {
      event.preventDefault();
      const text = input.value;
      input.value = '';
      void this.actions.sendChat(text);
    });
    const mic = h('button', { type: 'button', class: 'icon', 'aria-label': 'Microphone' }, 'Mic');
    mic.addEventListener('click', () => void this.actions.toggleMic());
    const human = h('button', { type: 'button', 'aria-label': 'Talk to a human' }, 'Talk to a human');
    human.addEventListener('click', () => void this.actions.talkToHuman());
    const end = h('button', { type: 'button', class: 'danger', 'aria-label': 'End demo' }, 'End');
    end.addEventListener('click', () => this.actions.end());
    const booking = this.bookingButton(state.bookingUrl);
    const lead = this.leadForm();
    const timer = h('span', { class: 'timer', 'aria-label': 'Demo time' });
    const rec = h('span', { class: 'rec', title: 'Recording', role: 'img', 'aria-label': 'Recording' });
    const language = this.languagePicker(state, 'Conversation language');
    this.live = { video, audio, avatar, name, captions, micBanner, reconnect, mic, language, booking, lead, timer, rec };
    return [
      this.top('Live demo', rec, timer),
      h(
        'div',
        { class: 'body live' },
        h('div', { class: 'stage' }, video, audio),
        h(
          'div',
          { class: 'side' },
          h('div', { class: 'who' }, avatar, h('div', {}, name, h('div', { class: 'note' }, 'AI assistant'))),
          reconnect,
          micBanner,
          h('p', { class: 'note landscape' }, 'Tip: turn your phone sideways for a bigger view.'),
          captions,
          lead,
          form,
          h('div', { class: 'controls' }, mic, language, human, booking, end),
        ),
      ),
    ];
  }

  private leadForm(): HTMLElement {
    const name = h('input', { type: 'text', 'aria-label': 'Your name', placeholder: 'Name', autocomplete: 'name' });
    const email = h('input', { type: 'email', 'aria-label': 'Work email', placeholder: 'Work email', autocomplete: 'email' });
    const company = h('input', { type: 'text', 'aria-label': 'Company', placeholder: 'Company', autocomplete: 'organization' });
    const submit = h('button', { type: 'submit', class: 'primary' }, 'Share details');
    const skip = h('button', { type: 'button' }, 'Not now');
    skip.addEventListener('click', () => this.actions.dismissLeadForm());
    const form = h('form', { class: 'lead', 'aria-label': 'Share your details' }, name, email, company, h('div', { class: 'controls' }, submit, skip));
    form.addEventListener('submit', (event) => {
      event.preventDefault();
      this.actions.submitLead({ name: name.value, email: email.value, company: company.value });
    });
    return form;
  }

  private updateLive(refs: LiveRefs, state: ViewState): void {
    attachTrack(refs.video, state.videoTrack);
    attachTrack(refs.audio, state.audioTrack);
    const persona = state.persona;
    const avatarImg = refs.avatar.querySelector('img');
    if (persona?.avatarUrl && avatarImg?.getAttribute('src') !== persona.avatarUrl) {
      refs.avatar.replaceChildren(h('img', { src: persona.avatarUrl, alt: '' }));
    } else if (!persona?.avatarUrl) {
      refs.avatar.textContent = initials(persona?.name ?? 'AI');
    }
    refs.avatar.classList.toggle('speaking', state.agentSpeaking);
    refs.name.textContent = persona?.name ?? 'Demo assistant';
    refs.captions.replaceChildren(
      ...state.captions.map((line) =>
        h('div', { class: `${line.speaker}${line.final ? '' : ' partial'}` }, `${line.speaker === 'you' ? 'You' : (persona?.name ?? 'Assistant')}: ${line.text}`),
      ),
    );
    refs.micBanner.hidden = state.phase !== 'paused_no_mic';
    refs.reconnect.hidden = !state.reconnecting;
    refs.mic.setAttribute('aria-pressed', String(state.micOn));
    refs.mic.setAttribute('aria-label', state.micOn ? 'Mute microphone' : 'Turn on microphone');
    refs.booking.hidden = state.bookingUrl === '';
    if (state.bookingUrl) refs.booking.href = state.bookingUrl;
    refs.lead.hidden = !state.leadForm;
    refs.timer.textContent = formatTimer(state.elapsedS, state.maxMinutes);
    refs.rec.hidden = !state.recording;
  }

  private renderConfirm(show: boolean): void {
    if (!show || !this.modal) {
      if (this.confirm) {
        this.confirm.remove();
        this.confirm = null;
        this.modal?.querySelector<HTMLElement>('[aria-label="Close demo"]')?.focus();
      }
      return;
    }
    if (this.confirm) return;
    const yes = h('button', { type: 'button', class: 'danger' }, 'End demo');
    yes.addEventListener('click', () => this.actions.close());
    const no = h('button', { type: 'button', class: 'primary' }, 'Keep watching');
    no.addEventListener('click', () => this.actions.cancelClose());
    this.confirm = h(
      'div',
      { class: 'confirm', role: 'alertdialog', 'aria-modal': 'true', 'aria-label': 'End the demo?' },
      h('div', {}, h('p', {}, 'End the demo and close?'), h('div', { class: 'row' }, no, yes)),
    );
    this.modal.append(this.confirm);
    no.focus();
  }
}

const attached = new WeakMap<HTMLMediaElement, MediaStreamTrack | null>();

function attachTrack(element: HTMLMediaElement, track: MediaStreamTrack | null): void {
  if ((attached.get(element) ?? null) === track) return;
  attached.set(element, track);
  element.srcObject = track ? new MediaStream([track]) : null;
  if (track) void element.play().catch(() => undefined); // autoplay may need the next click; the track stays attached
}
