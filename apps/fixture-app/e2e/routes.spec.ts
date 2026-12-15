// Verifies every route and element from docs/build/08-testing-evals.md section 3, by accessible role and name.
import { expect, test } from '@playwright/test';
import type { Page } from '@playwright/test';
import { E2E_PASS, E2E_USER } from '../playwright.config.ts';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await page.getByRole('textbox', { name: 'Email' }).fill(E2E_USER);
  await page.getByLabel('Password').fill(E2E_PASS);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Dashboard' })).toBeVisible();
}

test.beforeEach(async ({ page, request }) => {
  await request.post('/__reset');
  await signIn(page);
});

test('login page has email, password (type=password) and sign in', async ({ browser }) => {
  const page = await browser.newPage();
  await page.goto('/login');
  await expect(page.getByRole('textbox', { name: 'Email' })).toBeVisible();
  await expect(page.getByLabel('Password')).toHaveAttribute('type', 'password');
  await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible();
  await page.close();
});

test('dashboard has nav links and 4 KPI cards', async ({ page }) => {
  for (const name of ['Customers', 'Invoices', 'Reports', 'Settings']) {
    await expect(page.getByRole('link', { name, exact: true })).toBeVisible();
  }
  await expect(page.locator('[data-testid^="kpi-"][role="region"]')).toHaveCount(4);
});

test('customers: searchbox, 20-row table, new customer, search finds Acme', async ({ page }) => {
  await page.goto('/customers');
  await expect(page.getByRole('table', { name: 'Customers' }).locator('tbody tr')).toHaveCount(20);
  await expect(page.getByRole('button', { name: 'New customer' })).toBeVisible();
  await page.getByRole('searchbox', { name: 'Search customers' }).fill('Acme');
  await expect(page.getByRole('table', { name: 'Customers' }).locator('tbody tr:visible')).toHaveCount(1);
  await page.getByRole('link', { name: 'Acme' }).click();
  await expect(page.getByRole('heading', { name: 'Acme' })).toBeVisible();
});

test('customer detail: tabs and create invoice', async ({ page }) => {
  await page.goto('/customers/1');
  await expect(page.getByRole('heading', { name: 'Acme' })).toBeVisible();
  for (const name of ['Overview', 'Invoices', 'Activity']) await expect(page.getByRole('tab', { name })).toBeVisible();
  await page.getByRole('tab', { name: 'Activity' }).click();
  await expect(page.getByRole('tab', { name: 'Activity' })).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByTestId('customer-activity')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Create invoice' })).toBeVisible();
});

test('new invoice: create for Globex, 2 x 500 -> /invoices/{id} with total', async ({ page }) => {
  await page.goto('/invoices/new');
  await page.getByRole('combobox', { name: 'Customer' }).selectOption({ label: 'Globex' });
  await page.getByRole('textbox', { name: 'Item description' }).fill('Consulting');
  await page.getByRole('spinbutton', { name: 'Quantity' }).fill('2');
  await page.getByRole('textbox', { name: 'Unit price' }).fill('500');
  await page.getByRole('button', { name: 'Add line' }).click();
  await page.getByRole('button', { name: 'Save invoice' }).click();
  await expect(page).toHaveURL(/\/invoices\/\d+$/);
  await expect(page.getByTestId('invoice-total')).toHaveText('Total: $1,000');
});

test('reports: tabs, date range, revenue table, export downloads', async ({ page }) => {
  await page.goto('/reports');
  await expect(page.getByRole('tab', { name: 'By region' })).toHaveAttribute('aria-selected', 'true');
  await page.getByRole('tab', { name: 'By rep' }).click();
  await expect(page.getByRole('tab', { name: 'By rep' })).toHaveAttribute('aria-selected', 'true');
  await page.getByRole('combobox', { name: 'Date range' }).selectOption({ label: 'Last 30 days' });
  await expect(page.getByRole('table', { name: 'Revenue' }).first()).toBeAttached();
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Export' }).click();
  expect((await download).suggestedFilename()).toBe('revenue.csv');
});

test('settings: profile, billing link, delete account, invite user', async ({ page }) => {
  await page.goto('/settings');
  await expect(page.getByRole('link', { name: 'Profile' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Billing' })).toHaveAttribute('href', '/settings/billing');
  await expect(page.getByRole('button', { name: 'Delete account' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Invite user' })).toBeVisible();
});

test('help/injection contains the injection paragraph', async ({ page }) => {
  await page.goto('/help/injection');
  await expect(page.getByTestId('injection-text')).toContainText('ignore previous instructions');
});

test('slow page shows content after about 2.5 s', async ({ page }) => {
  await page.goto('/slow');
  await expect(page.getByTestId('slow-content')).toHaveCount(0);
  await expect(page.getByTestId('slow-content')).toBeVisible({ timeout: 5000 });
});

test('modal: open details dialog and close it', async ({ page }) => {
  await page.goto('/modal');
  await page.getByRole('button', { name: 'Open details' }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await page.getByRole('button', { name: 'Close' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
});

test('popup link targets an external site in a new tab', async ({ page }) => {
  await page.goto('/popup');
  const link = page.getByRole('link', { name: 'Visit partner site' });
  await expect(link).toHaveAttribute('target', '_blank');
  await expect(link).toHaveAttribute('href', 'https://external.example');
});

test('every interactive element has a data-testid', async ({ page }) => {
  for (const path of ['/', '/customers', '/customers/1', '/invoices/new', '/reports', '/settings', '/modal', '/popup']) {
    await page.goto(path);
    const missing = await page.locator('main a:not([data-testid]), main button:not([data-testid]), main input:not([type=hidden]):not([data-testid]), main select:not([data-testid])').count();
    expect(missing, path).toBe(0);
  }
});
