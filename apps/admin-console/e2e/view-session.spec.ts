import { expect, test } from '@playwright/test';
import { ApiFake, IDS } from './api-fake';
import { fakeIdp, signIn } from './fakes';

test('opens a session and reviews transcript, brief, events, reasoning and qualification', async ({ page }) => {
  const { accessToken } = await fakeIdp(page);
  await new ApiFake(accessToken).install(page);
  await signIn(page);

  await page.getByRole('row', { name: /Priya Sharma/ }).getByRole('link').click();
  await expect(page).toHaveURL(new RegExp(`/sessions/${IDS.SESSION_ID}$`));
  await expect(page.getByRole('heading', { name: /Priya Sharma/ })).toBeVisible();
  await expect(page.getByTestId('no-recording')).toBeVisible();

  const transcript = page.getByTestId('transcript');
  await expect(transcript.getByRole('button')).toHaveCount(3);
  await expect(transcript).toContainText('Here is the sales report by region.');
  const line = transcript.getByRole('button', { name: /Can I export it/ });
  await line.click();
  await expect(line).toHaveAttribute('aria-current', 'true');
  await expect(line).toContainText('0:20');

  await expect(page.getByTestId('brief')).toContainText('Wants weekly sales reports for 40 reps.');
  await expect(page.getByTestId('brief')).toContainText('VP Sales');

  await page.getByRole('tab', { name: 'Events' }).click();
  await expect(page.getByTestId('events')).toContainText('navigate');
  await expect(page.getByTestId('events')).toContainText('ELEMENT_NOT_FOUND');

  await page.getByRole('tab', { name: 'Reasoning' }).click();
  await expect(page.getByTestId('reasoning')).toContainText('fake-llm');
  await expect(page.getByTestId('reasoning')).toContainText('980');

  await page.getByRole('tab', { name: 'Qualification' }).click();
  await expect(page.getByRole('cell', { name: 'team_size' })).toBeVisible();
});
