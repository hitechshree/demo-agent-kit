import { expect, test, type Page } from '@playwright/test';

// Locators pierce the (E2E-only open) shadow root of <demo-agent-widget>.
const launcher = (page: Page) => page.getByRole('button', { name: /See it live/ });
const dialog = (page: Page) => page.getByRole('dialog', { name: 'Live product demo' });
const captions = (page: Page) => page.getByLabel('Live captions');

async function startVoice(page: Page): Promise<void> {
  await page.goto('/');
  await launcher(page).click();
  await expect(dialog(page)).toBeVisible();
  await dialog(page).getByRole('button', { name: 'Start with voice' }).click();
}

test('loader is small, only defines window.DemoAgent, and loads the app lazily', async ({ page }) => {
  const appRequests: string[] = [];
  page.on('request', (request) => {
    if (/widget-app|fake-transport|livekit/.test(request.url())) appRequests.push(request.url());
  });
  await page.goto('/');
  await expect(launcher(page)).toBeVisible();
  expect(await page.evaluate(() => typeof window.DemoAgent?.open)).toBe('function');
  expect(appRequests).toEqual([]);
  await launcher(page).hover();
  await expect.poll(() => appRequests.some((url) => url.endsWith('widget-app.js'))).toBe(true);
  expect(appRequests.some((url) => url.includes('fake-transport'))).toBe(false); // room code only on start
});

test('start with voice, see the product, talk through the microphone, chat, end', async ({ page }) => {
  await startVoice(page);
  await expect(dialog(page).getByRole('button', { name: 'Mute microphone' })).toBeVisible();
  await expect(captions(page)).toContainText('Hi, I am Ava');
  const video = dialog(page).getByLabel('Live product screen');
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.videoWidth)).toBeGreaterThan(0);

  // Voice: Chromium's fake microphone plays the generated speech WAV; the fake room "hears" it and the agent answers.
  await expect(captions(page)).toContainText('I heard you', { timeout: 15_000 });

  await dialog(page).getByLabel('Type a message').fill('What does the reports page show?');
  await dialog(page).getByLabel('Type a message').press('Enter');
  await expect(captions(page)).toContainText('You asked: What does the reports page show?');
  await expect(dialog(page).getByLabel('Demo time')).toHaveText(/^00:0\d \/ 30:00$/);

  const sent = await page.evaluate(() => window.__daFake?.sent ?? []);
  expect(sent).toContainEqual({ topic: 'chat', text: 'What does the reports page show?' });
  expect(sent.some((m) => m.topic === 'telemetry' && m.text.includes('"type":"mic"'))).toBe(true);

  const ended = page.evaluate(
    () => new Promise((resolve) => window.DemoAgent?.on('session_ended', (detail) => resolve(detail))),
  );
  await dialog(page).getByRole('button', { name: 'End demo' }).click();
  await expect(dialog(page).getByText('Thanks for taking the demo')).toBeVisible();
  expect(await ended).toMatchObject({ reason: 'visitor_ended' });

  const [request] = (await (await page.request.get('/__requests')).json()) as Record<string, unknown>[];
  expect(request).toMatchObject({ key: 'pk_test_e2e_widget', origin: 'http://127.0.0.1:4310', cookie: null });
  expect(request?.['body']).toMatchObject({ channel: 'widget', app_id: '0193c6a1-0000-7000-8000-000000000001' });
});

test('mic toggles with Space on the mic button', async ({ page }) => {
  await startVoice(page);
  const mic = dialog(page).getByRole('button', { name: 'Mute microphone' });
  await mic.focus();
  await page.keyboard.press('Space');
  await expect(dialog(page).getByRole('button', { name: 'Turn on microphone' })).toHaveAttribute('aria-pressed', 'false');
  expect(await page.evaluate(() => window.__daFake?.micEnabled)).toBe(false);
});

test('mic denied: banner, chat keeps working', async ({ page }) => {
  await page.addInitScript(() => {
    navigator.mediaDevices.getUserMedia = () => Promise.reject(new DOMException('denied', 'NotAllowedError'));
  });
  await startVoice(page);
  await expect(dialog(page).getByText('Mic blocked. You can type instead.')).toBeVisible();
  await dialog(page).getByLabel('Type a message').fill('hello');
  await dialog(page).getByRole('button', { name: 'Send message' }).click();
  await expect(captions(page)).toContainText('You asked: hello');
});

test('chat instead never asks for the microphone', async ({ page }) => {
  await page.addInitScript(() => {
    navigator.mediaDevices.getUserMedia = () => Promise.reject(new Error('should not be called'));
  });
  await page.goto('/');
  await launcher(page).click();
  await dialog(page).getByRole('button', { name: 'Chat instead' }).click();
  await expect(captions(page)).toContainText('Hi, I am Ava');
  await expect(dialog(page).getByText('Mic blocked')).toBeHidden();
});

test('agent ui messages: booking, recording, reconnect notice, end with summary', async ({ page }) => {
  await page.goto('/');
  await launcher(page).click();
  await dialog(page).getByRole('button', { name: 'Chat instead' }).click();
  const input = dialog(page).getByLabel('Type a message');
  await input.fill('book');
  await input.press('Enter');
  await expect(dialog(page).getByRole('link', { name: 'Book a call' })).toHaveAttribute(
    'href',
    'https://booking.example.test/demo',
  );
  await input.fill('record');
  await input.press('Enter');
  await expect(dialog(page).getByRole('img', { name: 'Recording' })).toBeVisible();
  await input.fill('drop');
  await input.press('Enter');
  await expect(dialog(page).getByText('Reconnecting...')).toBeVisible();
  await expect(dialog(page).getByText('Reconnecting...')).toBeHidden({ timeout: 5_000 });
  await input.fill('bye');
  await input.press('Enter');
  await expect(dialog(page).getByText('We looked at the dashboard and reports.')).toBeVisible();
  await dialog(page).getByRole('button', { name: 'Restart' }).click();
  await expect(dialog(page).getByRole('button', { name: 'Start with voice' })).toBeVisible();
});

test('Esc asks before ending a live demo; keyboard reaches the launcher', async ({ page }) => {
  await page.goto('/');
  await page.keyboard.press('Tab');
  await expect(launcher(page)).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(dialog(page).getByRole('button', { name: 'Start with voice' })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(captions(page)).toContainText('Hi, I am Ava');
  await page.keyboard.press('Escape');
  await expect(page.getByRole('alertdialog', { name: 'End the demo?' })).toBeVisible();
  await page.getByRole('button', { name: 'End demo' }).last().click();
  await expect(dialog(page)).toBeHidden();
  await expect(launcher(page)).toBeFocused();
});

test('?demo=open opens on load and open({prefill}) sends the visitor', async ({ page }) => {
  await page.goto('/?demo=open&utm_source=google');
  await expect(dialog(page)).toBeVisible();
  await page.evaluate(() => window.DemoAgent?.open({ prefill: { name: 'Priya', email: 'priya@acme.test' } }));
  await dialog(page).getByRole('button', { name: 'Chat instead' }).click();
  await expect(captions(page)).toContainText('Hi, I am Ava');
  const requests = (await (await page.request.get('/__requests')).json()) as { body: Record<string, unknown> }[];
  expect(requests.at(-1)?.body).toMatchObject({
    visitor: { name: 'Priya', email: 'priya@acme.test', company: null },
    utm: { source: 'google' },
    page_url: 'http://127.0.0.1:4310/',
  });
});

test('no capacity: friendly error with retry and booking fallback', async ({ page }) => {
  const errors: unknown[] = [];
  await page.exposeFunction('reportWidgetError', (detail: unknown) => errors.push(detail));
  await page.goto('/busy.html');
  await page.evaluate(() => window.DemoAgent?.on('error', (detail) => void window.reportWidgetError(detail)));
  await page.getByRole('button', { name: /See it live/ }).click();
  await dialog(page).getByRole('button', { name: 'Chat instead' }).click();
  await expect(dialog(page).getByRole('alert')).toContainText('All our demo agents are busy');
  await expect(dialog(page).getByRole('button', { name: 'Try again' })).toBeVisible();
  await expect(dialog(page).getByRole('link', { name: 'Book a call' })).toHaveAttribute(
    'href',
    'https://booking.example.test/fallback',
  );
  expect(errors).toContainEqual({ code: 'no_capacity' });
});

test('share link page opens full screen and uses the link channel without a widget key', async ({ page }) => {
  await page.goto('/link.html');
  await expect(dialog(page)).toBeVisible();
  await dialog(page).getByRole('button', { name: 'Chat instead' }).click();
  await expect(captions(page)).toContainText('Hi, I am Ava');
  const requests = (await (await page.request.get('/__requests')).json()) as Record<string, unknown>[];
  expect(requests.at(-1)).toMatchObject({ key: null, body: { channel: 'link', link_token: 'e2e-link-token-123' } });
});

declare global {
  interface Window {
    reportWidgetError: (detail: unknown) => Promise<void>;
  }
}
