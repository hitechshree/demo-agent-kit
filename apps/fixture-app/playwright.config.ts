import { defineConfig } from '@playwright/test';

const PORT = 4010;
// Throwaway credentials for the e2e server only (never the generated dev secrets).
export const E2E_USER = 'e2e@fixture.test';
export const E2E_PASS = 'e2e-only-password';

export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  reporter: [['list']],
  use: { baseURL: `http://127.0.0.1:${PORT}`, viewport: { width: 1280, height: 800 } },
  webServer: {
    command: 'node src/main.ts',
    url: `http://127.0.0.1:${PORT}/health`,
    reuseExistingServer: false,
    env: { PORT: String(PORT), FIXTURE_USER: E2E_USER, FIXTURE_PASS: E2E_PASS },
  },
});
