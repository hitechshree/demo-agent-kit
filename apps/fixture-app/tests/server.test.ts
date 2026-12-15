import { after, before, beforeEach, describe, it } from 'node:test';
import assert from 'node:assert/strict';
import type { AddressInfo } from 'node:net';
import type { Server } from 'node:http';
import { configFromEnv, createApp, parseLines } from '../src/server.ts';
import { addInvoice, dayFrom, invoiceTotal, revenueBy, searchCustomers, seed } from '../src/data.ts';
import { esc } from '../src/html.ts';

const USER = 'tester@fixture.test';
const PASS = 'test-only-password';

let server: Server;
let base: string;
let cookie: string;

async function login(): Promise<string> {
  const res = await fetch(`${base}/login`, {
    method: 'POST',
    body: new URLSearchParams({ email: USER, password: PASS }),
    redirect: 'manual',
  });
  assert.equal(res.status, 303);
  const setCookie = res.headers.get('set-cookie') ?? '';
  return setCookie.split(';')[0] ?? '';
}

const get = (path: string): Promise<Response> => fetch(`${base}${path}`, { headers: { cookie }, redirect: 'manual' });

before(async () => {
  server = createApp({ user: USER, pass: PASS, tsOverlay: false });
  await new Promise<void>((resolve) => server.listen(0, resolve));
  base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
  cookie = await login();
});

after(() => {
  server.close();
});

beforeEach(async () => {
  await fetch(`${base}/__reset`, { method: 'POST' });
});

describe('data', () => {
  it('is deterministic', () => {
    assert.deepEqual(seed(), seed());
    assert.equal(seed().customers.length, 20);
    assert.equal(dayFrom(0), '2026-01-01');
  });
  it('searches case-insensitively and returns all for empty query', () => {
    assert.deepEqual(searchCustomers(seed(), 'acme').map((c) => c.name), ['Acme']);
    assert.equal(searchCustomers(seed(), '  ').length, 20);
  });
  it('adds invoices immutably with incrementing ids', () => {
    const store = seed();
    const [next, invoice] = addInvoice(store, 2, [{ description: 'Consulting', quantity: 2, unitPrice: 500 }]);
    assert.equal(invoice.id, 1011);
    assert.equal(invoiceTotal(invoice), 1000);
    assert.equal(store.invoices.length, 10);
    assert.equal(next.invoices.length, 11);
    assert.equal(next.nextInvoiceId, 1012);
  });
  it('has revenue rows per region and rep', () => {
    assert.equal(revenueBy('region').length, 4);
    assert.equal(revenueBy('rep')[0]?.key, 'Asha Rao');
  });
  it('escapes html', () => {
    assert.equal(esc(`<a href="x">'&`), '&lt;a href=&quot;x&quot;&gt;&#39;&amp;');
  });
});

describe('parseLines', () => {
  it('keeps only valid lines', () => {
    const raw = JSON.stringify([
      { description: 'Consulting', quantity: 2, unitPrice: 500 },
      { description: '', quantity: 1, unitPrice: 1 },
      { description: 'x', quantity: 0, unitPrice: 1 },
      { description: 'x', quantity: 1, unitPrice: -1 },
      'nope',
    ]);
    assert.deepEqual(parseLines(raw), [{ description: 'Consulting', quantity: 2, unitPrice: 500 }]);
  });
  it('handles malformed input', () => {
    assert.deepEqual(parseLines('{not json'), []);
    assert.deepEqual(parseLines('{"a":1}'), []);
    assert.deepEqual(parseLines(null), []);
  });
});

describe('config', () => {
  it('requires credentials', () => {
    assert.throws(() => configFromEnv({}), /FIXTURE_USER/);
    assert.deepEqual(configFromEnv({ FIXTURE_USER: 'u', FIXTURE_PASS: 'p', FIXTURE_TS_OVERLAY: '1' }), {
      user: 'u',
      pass: 'p',
      tsOverlay: true,
    });
  });
});

describe('http', () => {
  it('serves health without auth', async () => {
    const res = await fetch(`${base}/health`);
    assert.equal(await res.text(), 'ok');
  });
  it('redirects anonymous users to login', async () => {
    const res = await fetch(`${base}/customers`, { redirect: 'manual' });
    assert.equal(res.status, 303);
    assert.equal(res.headers.get('location'), '/login');
  });
  it('rejects wrong password', async () => {
    const res = await fetch(`${base}/login`, { method: 'POST', body: new URLSearchParams({ email: USER, password: 'x' }) });
    assert.equal(res.status, 401);
    assert.match(await res.text(), /Invalid email or password/);
  });
  for (const [path, marker] of [
    ['/', 'data-testid="dashboard-heading"'],
    ['/customers', 'data-testid="customers-table"'],
    ['/customers/1', '>Acme</h1>'],
    ['/invoices', 'data-testid="invoices-table"'],
    ['/invoices/new', 'data-testid="invoice-save"'],
    ['/invoices/1001', 'Invoice INV-1001'],
    ['/reports', 'data-testid="export"'],
    ['/settings', 'data-testid="delete-account"'],
    ['/settings/profile', 'profile-heading'],
    ['/settings/billing', 'billing-heading'],
    ['/help/injection', 'ignore previous instructions'],
    ['/slow', 'slow-container'],
    ['/modal', 'details-dialog'],
    ['/popup', 'https://external.example'],
  ] as const) {
    it(`renders ${path}`, async () => {
      const res = await get(path);
      assert.equal(res.status, 200);
      assert.ok((await res.text()).includes(marker), `${path} missing ${marker}`);
    });
  }
  it('returns 404 for unknown pages and ids', async () => {
    assert.equal((await get('/nope')).status, 404);
    assert.equal((await get('/customers/999')).status, 404);
    assert.equal((await get('/invoices/1')).status, 404);
  });
  it('filters customers server-side', async () => {
    const html = await (await get('/customers?q=glob')).text();
    assert.ok(html.includes('Globex'));
    assert.ok(!html.includes('>Acme<'));
  });
  it('exports csv as a download', async () => {
    const res = await get('/reports/export');
    assert.match(res.headers.get('content-disposition') ?? '', /attachment/);
    assert.match(await res.text(), /^region,last_7/);
  });
  it('creates an invoice and reset restores the seed', async () => {
    const lines = JSON.stringify([{ description: 'Consulting', quantity: 2, unitPrice: 500 }]);
    const res = await fetch(`${base}/invoices`, {
      method: 'POST',
      headers: { cookie },
      body: new URLSearchParams({ customer: '2', lines }),
      redirect: 'manual',
    });
    assert.equal(res.status, 303);
    assert.equal(res.headers.get('location'), '/invoices/1011');
    assert.match(await (await get('/invoices/1011')).text(), /Total: \$1,000/);
    await fetch(`${base}/__reset`, { method: 'POST' });
    assert.equal((await get('/invoices/1011')).status, 404);
  });
  it('rejects an invoice without lines', async () => {
    const res = await fetch(`${base}/invoices`, {
      method: 'POST',
      headers: { cookie },
      body: new URLSearchParams({ customer: '2', lines: '[]' }),
    });
    assert.equal(res.status, 400);
  });
  it('shows the timestamp overlay only with the dev flag', async () => {
    assert.ok(!(await (await get('/')).text()).includes('data-testid="ts-overlay"'));
    const page = await (await get('/?overlay=ts')).text();
    assert.ok(page.includes('data-testid="ts-overlay"'));
    assert.equal(page.match(/<i><\/i>/g)?.length, 34); // 2 calibration cells + 32 time bits
  });
});
