import { expect, test } from '@playwright/test';
import { ApiFake } from './api-fake';
import { fakeIdp, signIn } from './fakes';

test('signs in with OIDC code + PKCE and calls the API with the bearer token', async ({ page }) => {
  const { accessToken } = await fakeIdp(page);
  const api = new ApiFake(accessToken);
  await api.install(page);

  await signIn(page);

  await expect(page.getByRole('cell', { name: 'Priya Sharma' })).toBeVisible();
  const sessionsCall = api.calls.find((c) => c.path.startsWith('/v1/sessions?'));
  expect(sessionsCall?.authorization).toBe(`Bearer ${accessToken}`);
  expect(api.calls.every((c) => c.authorization === `Bearer ${accessToken}`)).toBe(true);
});

test('keeps signed-out users on the login page', async ({ page }) => {
  await fakeIdp(page);
  await page.goto('/apps');
  await expect(page).toHaveURL(/\/login$/);
  await expect(page.getByTestId('sign-in')).toBeVisible();
});
