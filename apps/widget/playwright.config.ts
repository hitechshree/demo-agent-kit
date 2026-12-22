import { defineConfig } from '@playwright/test';

import { writeSpeechWav } from './e2e/speech-wav.ts';

const PORT = 4310;

// The widget E2E runs the built loader + app (dist-e2e, fake room transport) against a fake session API.
// Chromium's fake media flags turn a generated WAV into the microphone, so the voice path runs without WebRTC.
export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  timeout: 30_000,
  reporter: [['list']],
  use: {
    baseURL: `http://127.0.0.1:${PORT}`,
    viewport: { width: 1280, height: 800 },
    permissions: ['microphone'],
    launchOptions: {
      args: [
        '--use-fake-device-for-media-stream',
        '--use-fake-ui-for-media-stream',
        `--use-file-for-fake-audio-capture=${writeSpeechWav()}`,
        '--autoplay-policy=no-user-gesture-required',
      ],
    },
  },
  webServer: {
    command: 'node e2e/server.ts',
    url: `http://127.0.0.1:${PORT}/health`,
    reuseExistingServer: false,
    env: { PORT: String(PORT) },
  },
});
