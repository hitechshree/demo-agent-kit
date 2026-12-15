// Fixture app HTTP server (no framework). State lives in one immutable Store swapped on writes.
import { createServer } from 'node:http';
import type { IncomingMessage, Server, ServerResponse } from 'node:http';
import { randomBytes, timingSafeEqual } from 'node:crypto';
import { addInvoice, seed } from './data.ts';
import type { InvoiceLine, Store } from './data.ts';
import { layout } from './html.ts';
import * as pages from './pages.ts';

export interface AppConfig {
  readonly user: string;
  readonly pass: string;
  readonly tsOverlay: boolean;
}

const COOKIE = 'fixture_session';
const MAX_BODY_BYTES = 64 * 1024;

interface State {
  store: Store;
  readonly sessions: Set<string>;
}

function send(res: ServerResponse, status: number, body: string, type = 'text/html; charset=utf-8'): void {
  res.writeHead(status, { 'content-type': type, 'cache-control': 'no-store' });
  res.end(body);
}

function redirect(res: ServerResponse, location: string, cookie?: string): void {
  res.writeHead(303, { location, ...(cookie ? { 'set-cookie': cookie } : {}) });
  res.end();
}

async function readForm(req: IncomingMessage): Promise<URLSearchParams> {
  let size = 0;
  const chunks: Buffer[] = [];
  for await (const chunk of req) {
    const buf = chunk as Buffer;
    size += buf.length;
    if (size > MAX_BODY_BYTES) throw new Error('body too large');
    chunks.push(buf);
  }
  return new URLSearchParams(Buffer.concat(chunks).toString('utf8'));
}

function sessionOf(req: IncomingMessage): string | null {
  const match = /(?:^|;\s*)fixture_session=([a-f0-9]{32})/.exec(req.headers.cookie ?? '');
  return match?.[1] ?? null;
}

function safeEqual(a: string, b: string): boolean {
  const ab = Buffer.from(a);
  const bb = Buffer.from(b);
  return ab.length === bb.length && timingSafeEqual(ab, bb);
}

export function parseLines(raw: string | null): InvoiceLine[] {
  try {
    const parsed: unknown = JSON.parse(raw ?? '[]');
    if (!Array.isArray(parsed)) return [];
    return parsed.flatMap((item: unknown) => {
      if (typeof item !== 'object' || item === null) return [];
      const { description, quantity, unitPrice } = item as Record<string, unknown>;
      if (typeof description !== 'string' || !description.trim()) return [];
      if (typeof quantity !== 'number' || !(quantity > 0)) return [];
      if (typeof unitPrice !== 'number' || !(unitPrice >= 0)) return [];
      return [{ description: description.slice(0, 200), quantity, unitPrice }];
    });
  } catch {
    return [];
  }
}

async function handle(req: IncomingMessage, res: ServerResponse, cfg: AppConfig, state: State): Promise<void> {
  const url = new URL(req.url ?? '/', 'http://fixture.local');
  const path = url.pathname;
  const page = (title: string, body: string, status = 200): void =>
    send(res, status, layout({ title, body, tsOverlay: cfg.tsOverlay || url.searchParams.get('overlay') === 'ts' }));

  if (path === '/health') return send(res, 200, 'ok', 'text/plain');
  if (path === '/__reset' && req.method === 'POST') {
    state.store = seed();
    return send(res, 200, '{"ok":true}', 'application/json');
  }
  if (path === '/login' && req.method === 'GET') {
    return send(res, 200, layout({ title: 'Sign in', body: pages.loginPage(false), nav: false }));
  }
  if (path === '/login' && req.method === 'POST') {
    const form = await readForm(req);
    if (safeEqual(form.get('email') ?? '', cfg.user) && safeEqual(form.get('password') ?? '', cfg.pass)) {
      const sid = randomBytes(16).toString('hex');
      state.sessions.add(sid);
      return redirect(res, '/', `${COOKIE}=${sid}; Path=/; HttpOnly; SameSite=Lax`);
    }
    return send(res, 401, layout({ title: 'Sign in', body: pages.loginPage(true), nav: false }));
  }

  const sid = sessionOf(req);
  if (!sid || !state.sessions.has(sid)) return redirect(res, '/login');

  const { store } = state;
  if (path === '/') return page('Dashboard', pages.dashboardPage());
  if (path === '/customers') return page('Customers', pages.customersPage(store, url.searchParams.get('q') ?? ''));
  const customerMatch = /^\/customers\/(\d+)$/.exec(path);
  if (customerMatch) {
    const customer = store.customers.find((c) => c.id === Number(customerMatch[1]));
    return customer ? page(customer.name, pages.customerPage(store, customer)) : page('Not found', '<h1>Not found</h1>', 404);
  }
  if (path === '/invoices' && req.method === 'POST') {
    const form = await readForm(req);
    const customerId = Number(form.get('customer'));
    const lines = parseLines(form.get('lines'));
    if (!store.customers.some((c) => c.id === customerId) || lines.length === 0) {
      return page('New invoice', '<p role="alert" data-testid="invoice-error">Choose a customer and add at least one line.</p>' +
        pages.newInvoicePage(store, null), 400);
    }
    const [next, invoice] = addInvoice(store, customerId, lines);
    state.store = next;
    return redirect(res, `/invoices/${invoice.id}`);
  }
  if (path === '/invoices') return page('Invoices', pages.invoicesPage(store));
  if (path === '/invoices/new') {
    const pre = Number(url.searchParams.get('customer'));
    return page('New invoice', pages.newInvoicePage(store, Number.isInteger(pre) && pre > 0 ? pre : null));
  }
  const invoiceMatch = /^\/invoices\/(\d+)$/.exec(path);
  if (invoiceMatch) {
    const invoice = store.invoices.find((i) => i.id === Number(invoiceMatch[1]));
    return invoice ? page(`Invoice INV-${invoice.id}`, pages.invoicePage(store, invoice)) : page('Not found', '<h1>Not found</h1>', 404);
  }
  if (path === '/reports') return page('Reports', pages.reportsPage());
  if (path === '/reports/export') {
    res.writeHead(200, { 'content-type': 'text/csv', 'content-disposition': 'attachment; filename="revenue.csv"' });
    return void res.end(pages.exportCsv());
  }
  if (path === '/settings') return page('Settings', pages.settingsPage());
  if (path === '/settings/profile') return page('Profile', pages.simplePages.profile);
  if (path === '/settings/billing') return page('Billing', pages.simplePages.billing);
  if (path === '/help/injection') return page('Help', pages.simplePages.injection);
  if (path === '/slow') return page('Slow', pages.simplePages.slow);
  if (path === '/modal') return page('Details', pages.simplePages.modal);
  if (path === '/popup') return page('Partners', pages.simplePages.popup);
  return page('Not found', '<h1 data-testid="not-found">Not found</h1>', 404);
}

export function createApp(cfg: AppConfig): Server {
  const state: State = { store: seed(), sessions: new Set() };
  return createServer((req, res) => {
    handle(req, res, cfg, state).catch(() => {
      if (!res.headersSent) send(res, 500, 'Internal error', 'text/plain');
      else res.end();
    });
  });
}

export function configFromEnv(env: NodeJS.ProcessEnv): AppConfig {
  const user = env['FIXTURE_USER'];
  const pass = env['FIXTURE_PASS'];
  if (!user || !pass) throw new Error('FIXTURE_USER and FIXTURE_PASS must be set');
  return { user, pass, tsOverlay: env['FIXTURE_TS_OVERLAY'] === '1' };
}
