import { resolve } from 'node:path';

import { defineConfig } from 'vite';

// Production-mode build of the test harness (same CSS and modules as the real page), served by `vite preview`.
export const E2E_PORT = 5175;
const root = resolve(import.meta.dirname, '..');

export default defineConfig({
  root,
  base: './',
  preview: { host: '127.0.0.1', port: E2E_PORT, strictPort: true },
  build: {
    outDir: resolve(root, 'dist-e2e'),
    emptyOutDir: true,
    target: 'es2022',
    assetsInlineLimit: 0, // the slide image must be a same-origin URL, as in production
    rollupOptions: { input: resolve(root, 'e2e/harness.html') },
  },
});
