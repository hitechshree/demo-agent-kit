import { expect, test, type Page } from '@playwright/test';
import { ApiFake } from './api-fake';
import { fakeIdp, signIn } from './fakes';

// e2e/serve.mjs sends the Content-Security-Policy of nginx.conf on every response (ADR 0045). The console must work
// under it: Angular Material's runtime <style> elements need style-src 'unsafe-inline' (styles only); scripts stay 'self'.
async function collectViolations(page: Page): Promise<string[]> {
  const violations: string[] = [];
  page.on('console', (message) => {
    if (/Content Security Policy|Refused to/i.test(message.text())) violations.push(message.text());
  });
  await page.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (event) => {
      console.error(`Refused to load (CSP ${event.violatedDirective}): ${event.blockedURI}`);
    });
  });
  return violations;
}

test('the production build runs under the nginx CSP without violations', async ({ page }) => {
  const violations = await collectViolations(page);
  const response = await page.goto('/login');
  const csp = response?.headers()['content-security-policy'] ?? '';
  expect(csp).toContain("script-src 'self';");
  expect(csp).toContain("frame-ancestors 'none'");
  expect(csp).toContain("connect-src 'self' http://localhost:8081");

  const { accessToken } = await fakeIdp(page);
  await new ApiFake(accessToken).install(page);
  await signIn(page);
  await expect(page.getByRole('cell', { name: 'Priya Sharma' })).toBeVisible();
  await page.getByRole('link', { name: 'Apps' }).click();
  await page.getByRole('link', { name: 'Fixture CRM' }).click();
  await expect(page.getByText('http://localhost:4000/**')).toBeVisible();

  // The global stylesheet and Material's runtime <style> elements are applied (none blocked).
  expect(await page.evaluate(() => document.styleSheets.length)).toBeGreaterThan(1);
  expect(violations).toEqual([]);
});
