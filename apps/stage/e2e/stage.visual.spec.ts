// Visual regression and render-time tests for the stage page at 1280x720, driven through the fake room harness.
import { expect, test, type Page } from '@playwright/test';

const HARNESS = '/e2e/harness.html';
const RENDER_BUDGET_MS = 2000;

interface ReadyMessage {
  topic: string;
  type: string;
  first_frame_ms: number;
}

async function openStage(page: Page, captions: boolean): Promise<{ ready: ReadyMessage; wallMs: number }> {
  const started = Date.now();
  await page.goto(captions ? HARNESS : `${HARNESS}?captions=off`);
  await page.waitForFunction(() => window.stageTest.published.length > 0);
  const wallMs = Date.now() - started;
  const ready = (await page.evaluate(() => window.stageTest.published[0])) as ReadyMessage;
  await page.evaluate(() => {
    window.stageTest.agentName('agent-7f3a');
    window.stageTest.send('stage', { type: 'persona', name: 'Eva' });
  });
  await expect(page.getByTestId('status')).toBeHidden();
  return { ready, wallMs };
}

const send = (page: Page, message: unknown): Promise<void> =>
  page.evaluate((m) => window.stageTest.send('stage', m), message);

test.describe('stage page', () => {
  let cspViolations: string[] = [];

  test.beforeEach(({ page }) => {
    cspViolations = [];
    page.on('console', (msg) => {
      if (msg.type() === 'error' && /Content Security Policy/i.test(msg.text())) cspViolations.push(msg.text());
    });
  });

  test.afterEach(() => {
    expect(cspViolations).toEqual([]);
  });

  test('posts stage_ready within 2 s of load', async ({ page }) => {
    const { ready, wallMs } = await openStage(page, true);
    test.info().annotations.push({ type: 'render', description: `first_frame_ms=${ready.first_frame_ms} wall=${wallMs}` });
    expect(ready.topic).toBe('stage');
    expect(ready.type).toBe('stage_ready');
    expect(ready.first_frame_ms).toBeGreaterThan(0);
    expect(ready.first_frame_ms).toBeLessThanOrEqual(RENDER_BUDGET_MS);
    expect(wallMs).toBeLessThanOrEqual(RENDER_BUDGET_MS);
    await page.waitForTimeout(300);
    expect(await page.evaluate(() => window.stageTest.published.length)).toBe(1); // sent once
  });

  test('normal: product full-frame with the persona overlay', async ({ page }) => {
    await openStage(page, false);
    await expect(page.getByTestId('captions')).toBeHidden();
    await expect(page.getByTestId('persona-name')).toHaveText('Eva');
    await expect(page.getByTestId('persona-badge')).toHaveText('AI assistant');
    const box = await page.getByTestId('persona').boundingBox();
    expect(box).toEqual({ x: 16, y: 720 - 16 - 72, width: 260, height: 72 });
    await expect(page).toHaveScreenshot('normal.png');
  });

  test('captions: two lines at the bottom while the agent speaks', async ({ page }) => {
    await openStage(page, true);
    await page.evaluate(() => {
      window.stageTest.speaking(true);
      window.stageTest.send('captions', { speaker: 'Eva', text: 'Here is the sales report for last quarter.' });
      window.stageTest.caption({ id: 's2', speaker: 'Eva', text: 'Revenue grew in every region.', final: true });
      window.stageTest.caption({ id: 's3', speaker: 'Eva', text: '<b>Not HTML</b> stays text.', final: false });
    });
    await expect(page.getByTestId('captions').locator('.line')).toHaveText([
      'Revenue grew in every region.',
      '<b>Not HTML</b> stays text.',
    ]);
    await expect(page.getByTestId('avatar')).toHaveClass(/speaking/);
    const captionsBox = await page.getByTestId('captions').boundingBox();
    const personaBox = await page.getByTestId('persona').boundingBox();
    expect(personaBox !== null && captionsBox !== null && personaBox.y + personaBox.height <= captionsBox.y).toBe(true);
    await expect(page.getByTestId('captions')).toHaveCSS('font-size', '24px');
    await expect(page).toHaveScreenshot('captions.png');
  });

  test('slide mode: full-frame slide, product hidden, back to product on -1', async ({ page }) => {
    await openStage(page, true);
    const url = await page.evaluate(() => window.stageTest.slideUrl);
    await send(page, { type: 'slide', deck_id: 'deck-1', slide_index: 0, url });
    await expect(page.getByTestId('slide')).toBeVisible();
    await expect(page.getByTestId('product')).toBeHidden();
    await page.waitForFunction(() => (document.getElementById('slide') as HTMLImageElement).complete);
    await expect(page).toHaveScreenshot('slide.png');
    await send(page, { type: 'slide', deck_id: 'deck-1', slide_index: 1, url: 'https://evil.test/x.png' });
    await expect(page.getByTestId('slide')).toHaveAttribute('src', /slide/); // cross-origin ignored
    await send(page, { type: 'slide', deck_id: 'deck-1', slide_index: -1 });
    await expect(page.getByTestId('slide')).toBeHidden();
    await expect(page.getByTestId('product')).toBeVisible();
  });

  test('paused: pill with the resume phrase', async ({ page }) => {
    await openStage(page, false);
    await send(page, { type: 'presence', state: 'paused' });
    await expect(page.getByTestId('paused')).toHaveText("Paused - say 'Eva, resume'");
    await expect(page).toHaveScreenshot('paused.png');
    await send(page, { type: 'presence', state: 'active' });
    await expect(page.getByTestId('paused')).toBeHidden();
  });
});
