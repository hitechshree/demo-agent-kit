import { defineConfig } from 'vite';

// Same-origin assets only, no external fonts (06-frontend.md section 2).
export default defineConfig({
  base: './',
  server: { host: '127.0.0.1', port: 5174, strictPort: true },
  // livekit-client is most of the bundle; the stage page has no size budget (the widget does).
  build: { target: 'es2022', assetsInlineLimit: 100_000, chunkSizeWarningLimit: 700 },
});
