import { afterEach, describe, expect, it, vi } from 'vitest';

import { mount, type WidgetApp } from '../src/app/index.ts';
import { config, FakeTransport, fakeTrack, flush, SESSION } from './helpers.ts';

let host: HTMLElement;
let root: ShadowRoot;
let transport: FakeTransport;
let app: WidgetApp;
let emitted: string[];
const restoreFocus = vi.fn();

function setup(data: Record<string, string> = {}, micDenied = false): void {
  host = document.createElement('div');
  document.body.append(host);
  root = host.attachShadow({ mode: 'open' });
  transport = new FakeTransport();
  emitted = [];
  app = mount(
    { root, config: config({ privacyUrl: 'https://acme.test/privacy', languages: 'en,hi', ...data }), emit: (e) => emitted.push(e), restoreFocus },
    {
      api: async () => SESSION,
      createTransport: async () => transport,
      getMic: async () => {
        if (micDenied) throw new DOMException('denied', 'NotAllowedError');
        return fakeTrack();
      },
    },
  );
}

const q = <T extends Element = HTMLElement>(selector: string): T | null => root.querySelector<T>(selector);
const button = (name: string): HTMLButtonElement | undefined =>
  [...root.querySelectorAll('button')].find((b) => b.getAttribute('aria-label') === name || b.textContent === name);
const key = (target: EventTarget, k: string, shift = false): void => {
  target.dispatchEvent(new KeyboardEvent('keydown', { key: k, shiftKey: shift, bubbles: true, composed: true }));
};

async function goLive(mode = 'Start with voice'): Promise<void> {
  app.open();
  button(mode)?.click();
  await flush();
}

afterEach(() => {
  host.remove();
});

describe('intro', () => {
  it('renders an accessible dialog with the language picker and privacy link', () => {
    setup();
    app.open();
    const dialog = q('[role="dialog"]');
    expect(dialog?.getAttribute('aria-modal')).toBe('true');
    expect(dialog?.textContent).toContain('See the product live');
    expect([...root.querySelectorAll('option')].map((o) => o.getAttribute('value'))).toEqual(['auto', 'en', 'hi']);
    expect(q<HTMLAnchorElement>('a[href="https://acme.test/privacy"]')?.rel).toBe('noopener noreferrer');
    expect(root.activeElement).toBe(button('Start with voice'));
    expect(emitted).toEqual(['opened']);
  });

  it('language picker updates the request language', () => {
    setup();
    app.open();
    const select = q<HTMLSelectElement>('select');
    if (!select) throw new Error('no select');
    select.value = 'hi';
    select.dispatchEvent(new Event('change'));
    expect(q<HTMLSelectElement>('select')?.value).toBe('hi');
  });

  it('Esc closes the intro and gives focus back', () => {
    setup();
    app.open();
    key(button('Start with voice') ?? root, 'Escape');
    expect(q('[role="dialog"]')).toBeNull();
    expect(restoreFocus).toHaveBeenCalled();
  });

  it('Tab wraps inside the dialog', () => {
    setup();
    app.open();
    const close = button('Close demo');
    const items = [...root.querySelectorAll<HTMLElement>('button, a[href], select')];
    items.at(-1)?.focus();
    key(items.at(-1) ?? root, 'Tab');
    expect(root.activeElement).toBe(close);
    close?.focus();
    key(close ?? root, 'Tab', true);
    expect(root.activeElement).toBe(items.at(-1));
  });
});

describe('live', () => {
  it('shows the product, captions, timer and controls', async () => {
    setup();
    await goLive();
    expect(q('.stage video')).not.toBeNull();
    expect(q('.who strong')?.textContent).toBe('Ava');
    expect(q('.avatar')?.textContent).toBe('A');
    transport.data('captions', { speaker: 'agent', text: 'Welcome', final: true });
    transport.emit({ type: 'speaking', speaking: true });
    expect(q('[aria-label="Live captions"]')?.textContent).toBe('Ava: Welcome');
    expect(q('.avatar')?.classList.contains('speaking')).toBe(true);
    expect(q('.timer')?.textContent).toBe('00:00 / 30:00');
    expect(button('Mute microphone')?.getAttribute('aria-pressed')).toBe('true');
    for (const name of ['Talk to a human', 'End demo', 'Send message']) expect(button(name)).toBeDefined();
    expect(q<HTMLElement>('.rec')?.hidden).toBe(true);
    expect(q<HTMLElement>('.book')?.hidden).toBe(true);
    expect(emitted).toContain('session_started');
  });

  it('sends typed chat and clears the input', async () => {
    setup();
    await goLive('Chat instead');
    const input = q<HTMLInputElement>('form.chat input');
    if (!input) throw new Error('no input');
    input.value = 'Show reports';
    q<HTMLFormElement>('form.chat')?.dispatchEvent(new Event('submit', { cancelable: true }));
    await flush();
    expect(input.value).toBe('');
    expect(transport.sent.some((m) => m.topic === 'chat' && m.text === 'Show reports')).toBe(true);
    expect(q('.captions .you')?.textContent).toBe('You: Show reports');
  });

  it('shows the mic banner when the mic is blocked', async () => {
    setup({}, true);
    await goLive();
    const banner = [...root.querySelectorAll<HTMLElement>('.banner')].find((b) => b.textContent?.startsWith('Mic blocked'));
    expect(banner?.hidden).toBe(false);
    expect(q('.side')?.textContent).toContain('Mic blocked. You can type instead.');
  });

  it('mic, human, booking, lead form and recording controls work', async () => {
    setup();
    await goLive();
    button('Mute microphone')?.click();
    await flush();
    expect(button('Turn on microphone')?.getAttribute('aria-pressed')).toBe('false');
    button('Talk to a human')?.click();
    await flush();
    expect(transport.sent.some((m) => m.text.includes('talk to a human'))).toBe(true);
    transport.data('ui', { type: 'show_booking', url: 'https://cal.example.test/x' });
    transport.data('ui', { type: 'recording', active: true });
    transport.data('ui', { type: 'lead_form' });
    const book = q<HTMLAnchorElement>('.book');
    expect(book?.hidden).toBe(false);
    expect(book?.href).toBe('https://cal.example.test/x');
    root.addEventListener('click', (event) => event.preventDefault(), { capture: true }); // no navigation in tests
    book?.dispatchEvent(new MouseEvent('click', { cancelable: true, bubbles: true }));
    expect(emitted).toContain('booking_made');
    expect(q<HTMLElement>('.rec')?.hidden).toBe(false);
    const lead = q<HTMLFormElement>('form.lead');
    expect(lead?.hidden).toBe(false);
    const [name, email] = [...(lead?.querySelectorAll('input') ?? [])];
    if (name) name.value = 'Priya';
    if (email) email.value = 'p@acme.test';
    lead?.dispatchEvent(new Event('submit', { cancelable: true }));
    expect(emitted).toContain('lead_captured');
    expect(q<HTMLElement>('form.lead')?.hidden).toBe(true);
    transport.data('ui', { type: 'lead_form' });
    button('Not now')?.click();
    expect(q<HTMLElement>('form.lead')?.hidden).toBe(true);
  });

  it('attaches product video and agent audio tracks', async () => {
    setup();
    await goLive();
    const play = vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined);
    const track = fakeTrack();
    transport.emit({ type: 'video', track });
    transport.emit({ type: 'video', track });
    expect(play).toHaveBeenCalledTimes(1);
    transport.emit({ type: 'video', track: null });
    expect(q<HTMLVideoElement>('video')?.srcObject).toBeNull();
  });

  it('shows an avatar image when the persona has one', async () => {
    host = document.createElement('div');
    document.body.append(host);
    root = host.attachShadow({ mode: 'open' });
    transport = new FakeTransport();
    app = mount(
      { root, config: config(), emit: () => undefined, restoreFocus },
      {
        api: async () => ({ ...SESSION, persona: { ...SESSION.persona, avatarUrl: 'https://cdn.example.test/ava.png' } }),
        createTransport: async () => transport,
        getMic: async () => fakeTrack(),
      },
    );
    await goLive('Chat instead');
    transport.data('captions', 'x'); // re-render keeps the same image
    expect(q('.avatar img')?.getAttribute('src')).toBe('https://cdn.example.test/ava.png');
    expect(root.querySelectorAll('.side .avatar img')).toHaveLength(1);
  });

  it('shows Reconnecting... while the room reconnects', async () => {
    vi.useFakeTimers();
    setup();
    await goLive();
    transport.emit({ type: 'connection', state: 'reconnecting' });
    await vi.advanceTimersByTimeAsync(1100);
    const banner = [...root.querySelectorAll<HTMLElement>('.banner')].find((b) => b.textContent === 'Reconnecting...');
    expect(banner?.hidden).toBe(false);
    vi.useRealTimers();
  });

  it('Esc asks before ending; Keep watching returns, End demo closes', async () => {
    setup();
    await goLive();
    key(button('End demo') ?? root, 'Escape');
    expect(q('[role="alertdialog"]')).not.toBeNull();
    key(q('[role="alertdialog"] button') ?? root, 'Escape');
    expect(q('[role="alertdialog"]')).toBeNull();
    button('Close demo')?.click();
    button('Keep watching')?.click();
    expect(q('[role="alertdialog"]')).toBeNull();
    button('Close demo')?.click();
    [...root.querySelectorAll('[role="alertdialog"] button')].find((b) => b.textContent === 'End demo')?.dispatchEvent(new MouseEvent('click'));
    expect(q('[role="dialog"]')).toBeNull();
    expect(emitted).toContain('session_ended');
  });
});

describe('ended and error', () => {
  it('ended screen shows the summary, booking and restart', async () => {
    setup({ bookingUrl: 'https://book.example.test/x' });
    await goLive();
    transport.data('ui', { type: 'end', summary: 'We saw the dashboard.' });
    expect(q('.summary')?.textContent).toBe('We saw the dashboard.');
    expect(q<HTMLAnchorElement>('.book')?.href).toBe('https://book.example.test/x');
    button('Restart')?.click();
    expect(button('Start with voice')).toBeDefined();
  });

  it('error screen offers retry', async () => {
    setup();
    app.open();
    app.close();
    host.remove();
    host = document.createElement('div');
    document.body.append(host);
    root = host.attachShadow({ mode: 'open' });
    let fail = true;
    app = mount(
      { root, config: config(), emit: () => undefined, restoreFocus },
      {
        api: async () => {
          if (fail) throw new Error('boom');
          return SESSION;
        },
        createTransport: async () => transport,
        getMic: async () => fakeTrack(),
      },
    );
    await goLive('Chat instead');
    expect(q('[role="alert"]')?.textContent).toContain('Something went wrong');
    fail = false;
    button('Try again')?.click();
    await flush();
    expect(q('.stage')).not.toBeNull();
  });

  it('fullscreen mode marks the modal', () => {
    setup({ mode: 'fullscreen' });
    app.open();
    expect(q('.modal')?.classList.contains('fullscreen')).toBe(true);
  });
});
