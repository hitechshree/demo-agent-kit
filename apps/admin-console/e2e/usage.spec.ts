import { expect, test } from '@playwright/test';
import { readFile } from 'node:fs/promises';
import { ApiFake } from './api-fake';
import { ADMIN, type FakeUser, fakeIdp, signIn } from './fakes';

const OWNER: FakeUser = { ...ADMIN, sub: '00000000-0000-7000-8000-0000000000a1', email: 'owner@local.test', role: 'owner' };

test('shows the 80% banner and usage, and downloads the billing CSV', async ({ page }) => {
  const { accessToken } = await fakeIdp(page);
  const api = new ApiFake(accessToken);
  await api.install(page);
  await signIn(page);

  await expect(page.getByTestId('usage-banner')).toContainText("You have used 83% of this month's allowance");
  await page.getByRole('link', { name: 'Usage & billing' }).click();
  await expect(page).toHaveURL(/\/usage$/);
  await expect(page.getByTestId('minutes')).toContainText('250 / 300 (83%)');
  await expect(page.getByTestId('hard-stop').getByRole('switch')).toBeDisabled();

  await page.getByTestId('export-month').fill('2026-11');
  const download = page.waitForEvent('download');
  await page.getByTestId('export').click();
  const file = await download;
  expect(file.suggestedFilename()).toBe('usage-2026-11.csv');
  const path = await file.path();
  const csv = await readFile(path, 'utf8');
  expect(csv).toContain('2026-11,');
  expect(csv.split('\r\n')[0]).toContain('billed_minutes');
  expect(api.calls.some((c) => c.path === '/v1/usage/export?month=2026-11')).toBe(true);
});

test('an owner switches the hard stop on; the banner says new demos are blocked at 100%', async ({ page }) => {
  const { accessToken } = await fakeIdp(page, OWNER);
  const api = new ApiFake(accessToken);
  api.usage = { ...api.usage, minutes_used: 300, pct: 100, alert_level: 'reached' };
  await api.install(page);

  await page.goto('/usage');
  await expect(page).toHaveURL(/\/login$/);
  await page.getByTestId('sign-in').click();
  await expect(page.getByTestId('user')).toHaveText('owner@local.test (owner)');
  await expect(page.getByTestId('usage-banner')).toContainText('Demos keep running');

  await page.getByRole('link', { name: 'Usage & billing' }).click();
  const toggle = page.getByTestId('hard-stop').getByRole('switch');
  await expect(toggle).toBeEnabled();
  await toggle.click();
  await expect(page.getByText('Hard stop is on.')).toBeVisible();
  await expect(toggle).toHaveAttribute('aria-checked', 'true');
  const put = api.calls.find((c) => c.method === 'PUT' && c.path === '/v1/usage/settings');
  expect(put?.body).toEqual({ hard_stop: true });

  api.usage = { ...api.usage, blocked: true };
  await page.reload();
  await expect(page.getByTestId('usage-banner')).toContainText('New demos are blocked');
});
