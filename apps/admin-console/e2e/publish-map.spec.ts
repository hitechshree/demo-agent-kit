import { expect, test } from '@playwright/test';
import { ApiFake, IDS } from './api-fake';
import { fakeIdp, signIn } from './fakes';

test('edits a published product map as a new draft, sees validation inline, and publishes it', async ({ page }) => {
  const { accessToken } = await fakeIdp(page);
  const api = new ApiFake(accessToken);
  await api.install(page);
  await signIn(page);

  await page.getByRole('link', { name: 'Apps' }).click();
  await page.getByRole('link', { name: 'Fixture CRM' }).click();
  await expect(page.getByText('http://localhost:4000/**')).toBeVisible();
  await page.getByTestId('map-versions').getByRole('link', { name: 'v1', exact: true }).click();
  await expect(page.getByTestId('map-status')).toHaveText('published');

  const editor = page.getByTestId('map-json');
  const original = JSON.parse(await editor.inputValue()) as { notes: string; pages: unknown[]; features: unknown[] };

  // A feature that points to a missing page is a publish blocker; a typo'd key is a save error.
  await editor.fill(JSON.stringify({ ...original, features: [{ name: 'Export', description: 'CSV', talking_points: null, page_keys: ['reports.missing'], audiences: null, priority: 2, prority: 1 }] }, null, 2));
  await expect(page.getByTestId('issues')).toContainText('features[0].prority');
  await expect(page.getByTestId('issues')).toContainText('unknown page_key: reports.missing');
  await expect(page.getByTestId('save')).toBeDisabled();

  await editor.fill('{ "notes": "broken", ');
  await expect(page.getByTestId('issues')).toContainText('(json)');

  const fixed = { ...original, notes: 'v2: export feature', features: [{ name: 'Export', description: 'CSV export', talking_points: ['One click'], page_keys: ['reports.sales'], audiences: null, priority: 2 }] };
  await editor.fill(JSON.stringify(fixed, null, 2));
  await expect(page.getByTestId('issues')).toContainText('Valid');
  await page.getByTestId('save').click();

  await expect(page).toHaveURL(new RegExp(`/apps/${IDS.APP_ID}/maps/2$`));
  await expect(page.getByTestId('map-status')).toHaveText('draft');
  const put = api.calls.find((c) => c.method === 'PUT');
  expect(put?.headers['if-none-match']).toBe('*');
  expect(put?.body).toEqual(fixed);

  await page.getByTestId('publish').click();
  await expect(page.getByTestId('map-status')).toHaveText('published');
  await expect(page.getByTestId('notice')).toHaveText('Version 2 published.');
  expect(api.maps.map((m) => [m.version, m.status])).toEqual([
    [1, 'archived'],
    [2, 'published'],
  ]);
});
