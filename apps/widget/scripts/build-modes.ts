// Vite build modes (vite.config.ts). Kept apart so unit tests can check them without loading the Vite config.

/** Production and dev use a closed shadow root; only the E2E build and Vitest open it so tests can look inside. */
export function shadowMode(mode: string): ShadowRootMode {
  return mode.startsWith('e2e-') || mode === 'test' ? 'open' : 'closed';
}
