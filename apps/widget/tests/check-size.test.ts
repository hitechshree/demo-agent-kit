import { describe, expect, it } from 'vitest';

import { checkSizes, gzipSize, kb, type Budget } from '../scripts/check-size.ts';
import { shadowMode } from '../scripts/build-modes.ts';

const budget: Budget = { loader: 15_360, appOwn: 25_600, appTotal: 163_840, specAppTotal: 153_600 };

describe('checkSizes', () => {
  it('passes inside the budget', () => {
    const report = checkSizes(new Map([['widget.js', 2_000], ['widget-app.js', 9_000], ['livekit-transport-x.js', 100_000]]), budget);
    expect(report).toMatchObject({ loader: 2_000, appOwn: 9_000, appTotal: 109_000, failures: [], warnings: [] });
  });

  it('fails when the loader or the app is over budget, warns over the spec target', () => {
    const report = checkSizes(new Map([['widget.js', 20_000], ['widget-app.js', 9_000], ['livekit-transport-x.js', 150_000]]), budget);
    expect(report.failures).toEqual(['loader (widget.js): 19.5 KB gzipped > budget 15.0 KB']);
    expect(report.warnings).toHaveLength(1);
    expect(checkSizes(new Map([['widget.js', 1], ['widget-app.js', 1], ['lk.js', 170_000]]), budget).failures).toHaveLength(1);
  });

  it('fails when files are missing', () => {
    expect(checkSizes(new Map(), budget).failures).toEqual(['widget.js missing', 'widget-app.js missing']);
  });

  it('gzips and formats', () => {
    expect(gzipSize(new Uint8Array(10_000))).toBeLessThan(200);
    expect(kb(1536)).toBe('1.5 KB');
  });
});

describe('build modes', () => {
  it('production builds use a closed shadow root; only tests and E2E open it', () => {
    expect(shadowMode('loader')).toBe('closed');
    expect(shadowMode('app')).toBe('closed');
    expect(shadowMode('development')).toBe('closed');
    expect(shadowMode('e2e-loader')).toBe('open');
    expect(shadowMode('test')).toBe('open');
  });
});
