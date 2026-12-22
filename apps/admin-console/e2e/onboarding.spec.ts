import { expect, test } from '@playwright/test';
import { ApiFake, IDS } from './api-fake';
import { fakeIdp, signIn } from './fakes';

test('walks the onboarding wizard: stores credentials, imports a map and opens the draft', async ({ page }) => {
  const { accessToken } = await fakeIdp(page);
  const api = new ApiFake(accessToken);
  await api.install(page);
  await signIn(page);

  await page.getByRole('link', { name: 'Onboarding' }).click();
  await expect(page).toHaveURL(new RegExp(`/onboarding$`));
  await expect(page.getByTestId('progress')).toHaveText('3 of 6 steps done');
  await expect(page.getByTestId('time-to-live')).toContainText('within target');

  // The first open step (credentials) is expanded.
  await page.getByTestId('cred-username').fill('demo@fixture.test');
  await page.getByTestId('cred-password').fill('not-a-real-password');
  await page.getByTestId('cred-save').click();
  await expect(page.getByTestId('notice')).toHaveText('Demo account stored.');
  await expect(page.getByTestId('progress')).toHaveText('4 of 6 steps done');
  await expect(page.getByTestId('cred-username')).toHaveCount(0);
  const put = api.calls.find((c) => c.method === 'PUT' && c.path.endsWith('/credentials'));
  expect(put?.body).toEqual({ username: 'demo@fixture.test', password: 'not-a-real-password', totp_secret: null });

  await page.locator('[data-step="map"] .head').click();
  await page.getByTestId('map-import-text').fill(JSON.stringify({ format_version: 1, pages: [] }));
  await page.getByTestId('map-import').click();
  await expect(page.getByRole('alert')).toContainText('pages: At least one page is required.');

  const doc = {
    format_version: 1,
    notes: 'imported in the wizard',
    pages: [{ page_key: 'home', url_pattern: '/', title: 'Home', purpose: 'Start', reach_steps: [], key_elements: [], screenshot_ref: null }],
    features: [],
  };
  await page.getByTestId('map-import-text').fill(JSON.stringify(doc));
  await page.getByTestId('map-import').click();
  await expect(page.getByTestId('import-report')).toContainText('1 page(s), 0 feature(s).');
  await page.getByTestId('import-report').getByRole('link').click();
  await expect(page).toHaveURL(new RegExp(`/apps/${IDS.APP_ID}/maps/2/visual$`));
  await expect(page.getByTestId('map-status')).toHaveText('draft');
});
