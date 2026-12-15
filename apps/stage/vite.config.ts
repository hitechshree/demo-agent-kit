import { defineConfig, loadEnv } from 'vite';

import { livekitOrigin } from './src/stage.ts';

// Same-origin assets only, no external fonts (06-frontend.md section 2). The CSP allows websockets only to the
// LiveKit server this build is configured for (VITE_LIVEKIT_URL), plus its https origin for the signal API.
export default defineConfig(({ mode }) => {
  const origin = livekitOrigin(loadEnv(mode, process.cwd(), 'VITE_')['VITE_LIVEKIT_URL']);
  const httpOrigin = origin.replace(/^ws/, 'http');
  return {
    base: './',
    server: { host: '127.0.0.1', port: 5174, strictPort: true },
    // livekit-client is most of the bundle; the stage page has no size budget (the widget does).
    build: { target: 'es2022', assetsInlineLimit: 100_000, chunkSizeWarningLimit: 700 },
    plugins: [
      {
        name: 'stage-csp',
        transformIndexHtml: (html: string) => html.replace('__LIVEKIT_ORIGIN__', `${origin} ${httpOrigin}`),
      },
    ],
  };
});
