// Test host for the widget E2E: serves the e2e build under /widget/v1/, host pages, and a fake
// POST /v1/sessions with the 03-api.md 4.1 shape (key + Origin check like Core.Api). No other dependencies.
import { readFileSync } from 'node:fs';
import { createServer, type IncomingMessage, type ServerResponse } from 'node:http';
import { extname, join, normalize } from 'node:path';
import { fileURLToPath } from 'node:url';

export const E2E_PORT = Number(process.env['PORT'] ?? 4310);
export const E2E_KEY = 'pk_test_e2e_widget';
export const BUSY_KEY = 'pk_test_busy_widget';
export const E2E_APP = '0193c6a1-0000-7000-8000-000000000001';
const ORIGIN = `http://127.0.0.1:${E2E_PORT}`;
const here = fileURLToPath(new URL('.', import.meta.url));
const dist = join(here, '..', 'dist-e2e');
const TYPES: Record<string, string> = { '.js': 'text/javascript', '.html': 'text/html; charset=utf-8' };
const requests: unknown[] = [];

function send(res: ServerResponse, status: number, body: string, type = 'application/json'): void {
  res.writeHead(status, { 'Content-Type': type, 'Cache-Control': 'no-store' });
  res.end(body);
}

function file(res: ServerResponse, base: string, name: string): void {
  const path = normalize(join(base, name));
  if (!path.startsWith(base)) return send(res, 404, 'not found', 'text/plain');
  try {
    send(res, 200, readFileSync(path, 'utf8'), TYPES[extname(path)] ?? 'text/plain');
  } catch {
    send(res, 404, 'not found', 'text/plain');
  }
}

async function readBody(req: IncomingMessage): Promise<string> {
  let body = '';
  for await (const chunk of req) body += String(chunk);
  return body;
}

async function createSession(req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = JSON.parse(await readBody(req)) as Record<string, unknown>;
  const key = req.headers['x-widget-key'];
  requests.push({ key: key ?? null, origin: req.headers.origin ?? null, cookie: req.headers.cookie ?? null, body });
  if (body['channel'] === 'widget') {
    if (key === BUSY_KEY) {
      res.setHeader('Retry-After', '5');
      return send(res, 503, JSON.stringify({ type: 'https://errors.demoagent.dev/no_capacity', status: 503 }));
    }
    if (key !== E2E_KEY) return send(res, 401, JSON.stringify({ status: 401 }));
    if (req.headers.origin !== ORIGIN) return send(res, 403, JSON.stringify({ status: 403 }));
  } else if (body['channel'] !== 'link' || body['link_token'] !== 'e2e-link-token-123') {
    return send(res, 404, JSON.stringify({ status: 404 }));
  }
  send(
    res,
    201,
    JSON.stringify({
      session_id: '0193c6f2-0000-7000-8000-00000000abcd',
      livekit_url: 'ws://127.0.0.1:7880',
      token: 'fake-visitor-token',
      persona: { name: 'Ava', avatar_url: null, languages: ['en', 'hi'] },
      max_minutes: 30,
    }),
  );
}

export const server = createServer((req, res) => {
  const url = new URL(req.url ?? '/', ORIGIN);
  if (req.method === 'POST' && url.pathname === '/v1/sessions') {
    createSession(req, res).catch(() => send(res, 400, '{}'));
    return;
  }
  if (url.pathname === '/__requests') return send(res, 200, JSON.stringify(requests));
  if (url.pathname === '/health') return send(res, 200, 'ok', 'text/plain');
  if (url.pathname.startsWith('/widget/v1/')) return file(res, dist, url.pathname.slice('/widget/v1/'.length));
  const page = url.pathname === '/' ? 'host.html' : url.pathname.slice(1);
  return file(res, join(here, 'pages'), page);
});

server.listen(E2E_PORT, '127.0.0.1');
