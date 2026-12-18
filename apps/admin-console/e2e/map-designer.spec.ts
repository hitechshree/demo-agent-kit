import { expect, test } from '@playwright/test';
import { ApiFake, IDS } from './api-fake';
import { fakeIdp, signIn } from './fakes';

test('edits a map visually: page fields, a feature, never-press, save as draft and publish', async ({ page }) => {
  const { accessToken } = await fakeIdp(page);
  const api = new ApiFake(accessToken);
  await api.install(page);
  await signIn(page);

  await page.getByRole('link', { name: 'Apps' }).click();
  await page.getByRole('link', { name: 'Fixture CRM' }).click();
  await page.getByRole('link', { name: 'Visual editor v1' }).click();
  await expect(page.getByTestId('map-status')).toHaveText('published');
  await expect(page.getByTestId('page-list').getByRole('listitem')).toHaveCount(2);
  await expect(page.getByTestId('diff-summary')).toHaveText('0 change(s) vs published');

  // Never-press applies to the app at once through the forbidden-rules API.
  await page.locator('[data-element="Delete account"]').getByTestId('mark-never-press').click();
  await page.getByTestId('never-press-reason').fill('Destructive: deletes the demo account');
  await page.getByTestId('never-press-confirm').click();
  await expect(page.locator('[data-element="Delete account"]').getByTestId('never-press-chip')).toBeVisible();
  expect(api.rules).toEqual([
    { id: 'rule-1', kind: 'element', pattern: { role: 'button', name_regex: '^Delete account$' }, reason: 'Destructive: deletes the demo account', enabled: true },
  ]);

  await page.getByTestId('page-list').getByRole('button', { name: /Sales report/ }).click();
  await page.getByTestId('page-title').fill('Sales by region');
  await page.getByTestId('page-title').blur();
  await page.getByTestId('add-feature').click();
  await page.getByTestId('feature-name').fill('Regional export');
  await page.getByTestId('feature-name').blur();
  await page.getByTestId('feature-points').fill('One click CSV\nScheduled weekly');
  await page.getByTestId('feature-points').blur();
  await expect(page.getByTestId('diff-summary')).toHaveText('2 change(s) vs published');

  await page.getByTestId('save').click();
  await expect(page).toHaveURL(new RegExp(`/apps/${IDS.APP_ID}/maps/2/visual$`));
  await expect(page.getByTestId('map-status')).toHaveText('draft');
  const put = api.calls.find((c) => c.method === 'PUT');
  expect(put?.headers['if-none-match']).toBe('*');
  const body = put?.body as { pages: { page_key: string; title: string }[]; features: { name: string; page_keys: string[]; talking_points: string[] }[] };
  expect(body.pages.map((p) => p.title)).toEqual(['Home', 'Sales by region']);
  expect(body.features).toEqual([
    expect.objectContaining({ name: 'Regional export', page_keys: ['reports.sales'], talking_points: ['One click CSV', 'Scheduled weekly'] }),
  ]);
  // The never-press rule came back with the new version (rules are per app). The selected page is kept, so go back
  // to Home, where the element is.
  await page.getByTestId('page-list').getByRole('button', { name: /^Home/ }).click();
  await expect(page.locator('[data-element="Delete account"]').getByTestId('never-press-chip')).toBeVisible();

  await page.getByTestId('publish').click();
  await expect(page.getByTestId('map-status')).toHaveText('published');
  await expect(page.getByTestId('notice')).toHaveText('Version 2 published.');
});
