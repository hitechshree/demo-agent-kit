import { defineConfig } from '@playwright/test';

const PORT = 4310;

/** E2E against the production build; the IdP and Core.Api are faked by route interception (ADR 0020). */
export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  timeout: 60_000,
  reporter: [['list']],
  use: { baseURL: `http://127.0.0.1:${PORT}`, viewport: { width: 1400, height: 900 }, trace: 'retain-on-failure' },
  webServer: {
    command: 'node e2e/serve.mjs',
    url: `http://127.0.0.1:${PORT}/`,
    reuseExistingServer: false,
    env: { PORT: String(PORT) },
  },
});
