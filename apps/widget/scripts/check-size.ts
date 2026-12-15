// Bundle size gate (06-frontend.md 1.2, ADR 0018): gzipped sizes of the built widget against size-budget.json.
// Exit 1 when a budget is exceeded, so CI fails. Usage: node scripts/check-size.ts dist
import { readdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';

export interface Budget {
  readonly loader: number;
  readonly appOwn: number;
  readonly appTotal: number;
  readonly specAppTotal: number;
}

export interface SizeReport {
  readonly loader: number;
  readonly appOwn: number;
  readonly appTotal: number;
  readonly failures: readonly string[];
  readonly warnings: readonly string[];
}

export const LOADER_FILE = 'widget.js';
export const APP_FILE = 'widget-app.js';

export function gzipSize(bytes: Uint8Array): number {
  return gzipSync(bytes, { level: 9 }).length;
}

/** sizes: gzipped size per .js file in the build output. */
export function checkSizes(sizes: ReadonlyMap<string, number>, budget: Budget): SizeReport {
  const loader = sizes.get(LOADER_FILE);
  const appOwn = sizes.get(APP_FILE);
  const failures: string[] = [];
  if (loader === undefined) failures.push(`${LOADER_FILE} missing`);
  if (appOwn === undefined) failures.push(`${APP_FILE} missing`);
  // Everything except the loader is downloaded for a demo: the app entry and its lazy chunks (livekit-client).
  const appTotal = [...sizes].filter(([name]) => name !== LOADER_FILE).reduce((sum, [, size]) => sum + size, 0);
  const over = (name: string, size: number, limit: number): void => {
    if (size > limit) failures.push(`${name}: ${kb(size)} gzipped > budget ${kb(limit)}`);
  };
  over('loader (widget.js)', loader ?? 0, budget.loader);
  over('app code (widget-app.js)', appOwn ?? 0, budget.appOwn);
  over('app incl. livekit-client', appTotal, budget.appTotal);
  const warnings =
    appTotal > budget.specAppTotal
      ? [`app incl. livekit-client ${kb(appTotal)} is over the spec target ${kb(budget.specAppTotal)} (ADR 0018)`]
      : [];
  return { loader: loader ?? 0, appOwn: appOwn ?? 0, appTotal, failures, warnings };
}

export function kb(bytes: number): string {
  return `${(bytes / 1024).toFixed(1)} KB`;
}

function main(dir: string): number {
  const budget = JSON.parse(readFileSync(new URL('../size-budget.json', import.meta.url), 'utf8')) as Budget;
  const sizes = new Map(
    readdirSync(dir)
      .filter((name) => name.endsWith('.js'))
      .map((name) => [name, gzipSize(readFileSync(join(dir, name)))] as const),
  );
  const report = checkSizes(sizes, budget);
  process.stdout.write(
    `widget.js ${kb(report.loader)} | widget-app.js ${kb(report.appOwn)} | app incl. livekit-client ${kb(report.appTotal)}\n`,
  );
  for (const warning of report.warnings) process.stdout.write(`WARNING: ${warning}\n`);
  for (const failure of report.failures) process.stderr.write(`FAIL: ${failure}\n`);
  return report.failures.length > 0 ? 1 : 0;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = main(process.argv[2] ?? 'dist');
}
