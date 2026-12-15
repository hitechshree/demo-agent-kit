/// <reference types="vitest/config" />
import { fileURLToPath } from 'node:url';
import { defineConfig, loadEnv, type Plugin, type UserConfig } from 'vite';

import { shadowMode } from './scripts/build-modes.ts';

// Two library builds (06-frontend.md 1.2):
//   mode loader -> dist/widget.js      IIFE named DemoAgent (= window.DemoAgent), no livekit-client
//   mode app    -> dist/widget-app.js  ES module, mount(); livekit-client in a lazy chunk next to it
// The e2e-* modes build the same into dist-e2e/ with the LiveKit transport replaced by a fake (WebRTC is not
// available to the Playwright run); production builds never contain the fake.
const fakeTransport = fileURLToPath(new URL('./e2e/fake-transport.ts', import.meta.url));

/** Dev host page values (index.html `%NAME%`), from the repo .env; defaults suit the seeded fixture app. */
function devPageValues(mode: string): Plugin {
  const env = { ...loadEnv(mode, fileURLToPath(new URL('../..', import.meta.url)), 'WIDGET_'), ...process.env };
  const values: Record<string, string> = {
    WIDGET_PUBLISHABLE_KEY: env['WIDGET_PUBLISHABLE_KEY'] ?? '',
    WIDGET_DEV_APP_ID: env['WIDGET_DEV_APP_ID'] || '00000000-0000-7000-8000-000000000021',
    WIDGET_DEV_API_ORIGIN: env['WIDGET_DEV_API_ORIGIN'] || 'http://localhost:8080',
  };
  const escape = (value: string): string => value.replace(/[&"<>]/g, (c) => `&#${c.charCodeAt(0)};`);
  return {
    name: 'widget-dev-page',
    transformIndexHtml: (html) => html.replace(/%(WIDGET_[A-Z_]+)%/g, (_m, name: string) => escape(values[name] ?? '')),
  };
}

/** Dev server: /widget.js and /widget-app.js map to the TypeScript entries, like the built files side by side. */
function devEntries(): Plugin {
  return {
    name: 'widget-dev-entries',
    apply: 'serve',
    resolveId: (id) => (id === '/widget.js' ? fileURLToPath(new URL('./src/loader.ts', import.meta.url)) : null),
    configureServer(server) {
      server.middlewares.use((req, _res, next) => {
        if (req.url?.startsWith('/widget.js')) req.url = '/src/loader.ts';
        else if (req.url?.startsWith('/widget-app.js')) req.url = '/src/app/index.ts';
        next();
      });
    },
  };
}

export default defineConfig(({ mode }): UserConfig => {
  const e2e = mode.startsWith('e2e-');
  const outDir = e2e ? 'dist-e2e' : 'dist';
  const common: UserConfig = {
    define: { __DA_SHADOW_MODE__: JSON.stringify(shadowMode(mode)) },
    server: { host: '127.0.0.1', port: 5173, strictPort: true },
    plugins: [devEntries(), devPageValues(mode)],
    test: {
      environment: 'happy-dom',
      environmentOptions: { happyDOM: { settings: { handleDisabledFileLoadingAsSuccess: true } } },
      include: ['tests/**/*.test.ts'],
      coverage: {
        provider: 'v8',
        include: ['src/**/*.ts'],
        // Needs a LiveKit server (WebRTC); exercised through the fake in E2E and by the manual in-room check.
        exclude: ['src/app/livekit-transport.ts', 'src/loader.ts'],
        thresholds: { lines: 80, statements: 80, functions: 80, branches: 75 },
        reporter: ['text-summary', 'text'],
      },
    },
  };
  if (mode === 'loader' || mode === 'e2e-loader') {
    return {
      ...common,
      build: {
        outDir,
        emptyOutDir: true,
        target: 'es2022',
        minify: true,
        lib: { entry: 'src/loader.ts', name: 'DemoAgent', formats: ['iife'], fileName: () => 'widget.js' },
      },
    };
  }
  if (mode === 'app' || mode === 'e2e-app') {
    return {
      ...common,
      resolve: e2e ? { alias: [{ find: /^\.\/livekit-transport\.ts$/, replacement: fakeTransport }] } : {},
      build: {
        outDir,
        emptyOutDir: false,
        target: 'es2022',
        minify: true,
        lib: { entry: 'src/app/index.ts', formats: ['es'], fileName: () => 'widget-app.js' },
        // Vite keeps whitespace in ES library output; the widget ships to browsers, so minify fully.
        rolldownOptions: { output: { minify: true } },
      },
    };
  }
  return common;
});
