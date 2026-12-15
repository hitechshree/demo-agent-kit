import { defineConfig } from '@playwright/test';

import { E2E_PORT } from './e2e/vite.e2e.config.ts';

// Screenshots differ per OS (font rasterising, video colour conversion), so baselines live in one folder per
// platform: e2e/__screenshots__/<platform>/ (ADR 0025). A platform without baselines writes them on first run
// when UPDATE_MISSING_SNAPSHOTS=1 (CI does this and uploads them as an artifact for review).
export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  reporter: [['list']],
  snapshotPathTemplate: '{testDir}/__screenshots__/{platform}/{arg}{ext}',
  updateSnapshots: process.env['UPDATE_MISSING_SNAPSHOTS'] === '1' ? 'missing' : 'none',
  expect: { toHaveScreenshot: { maxDiffPixelRatio: 0.01, threshold: 0.2, animations: 'disabled' } },
  use: {
    baseURL: `http://127.0.0.1:${E2E_PORT}`,
    viewport: { width: 1280, height: 720 },
    deviceScaleFactor: 1,
    browserName: 'chromium',
  },
  webServer: {
    command: 'npx vite build -c e2e/vite.e2e.config.ts --logLevel warn && npx vite preview -c e2e/vite.e2e.config.ts',
    url: `http://127.0.0.1:${E2E_PORT}/e2e/harness.html`,
    reuseExistingServer: false,
    timeout: 120_000,
  },
});
