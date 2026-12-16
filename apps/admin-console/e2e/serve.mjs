// Serves the production build (dist/admin-console/browser) for Playwright, with the SPA fallback to index.html.
// No API proxy: E2E tests intercept /v1 and the IdP in the browser (e2e/fakes.ts). Every response carries the
// Content-Security-Policy of nginx.conf (OIDC_ORIGIN = the fake IdP's origin), so the suite runs under the real CSP.
import { createReadStream, existsSync, readFileSync, statSync } from 'node:fs';
import { createServer } from 'node:http';
import { dirname, extname, join, normalize, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../dist/admin-console/browser');
const port = Number(process.env.PORT ?? 4310);
const OIDC_ORIGIN = 'http://localhost:8081';

/** The CSP header value from nginx.conf with its template variables filled in as in the container. */
function contentSecurityPolicy() {
  const conf = readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), '../nginx.conf'), 'utf8');
  const match = /add_header Content-Security-Policy "([^"]+)" always;/.exec(conf);
  if (!match) throw new Error('nginx.conf has no Content-Security-Policy header');
  return match[1].replaceAll('${OIDC_ORIGIN}', OIDC_ORIGIN).replaceAll(' ${CSP_MEDIA_ORIGINS}', '');
}

const csp = contentSecurityPolicy();
const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.ico': 'image/x-icon', '.json': 'application/json' };

createServer((req, res) => {
  const path = normalize(decodeURIComponent(new URL(req.url ?? '/', 'http://x').pathname));
  let file = join(root, path);
  if (!file.startsWith(root) || !existsSync(file) || statSync(file).isDirectory()) file = join(root, 'index.html');
  res.writeHead(200, { 'Content-Type': types[extname(file)] ?? 'application/octet-stream', 'Content-Security-Policy': csp });
  createReadStream(file).pipe(res);
}).listen(port, '127.0.0.1', () => console.log(`admin-console e2e server on http://127.0.0.1:${port}`));
