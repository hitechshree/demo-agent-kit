import { type Page, type Route, expect } from '@playwright/test';
import { createSign, generateKeyPairSync } from 'node:crypto';

/**
 * Network fakes for E2E. The app is the unmodified production build: it runs the real OIDC code + PKCE flow against
 * `http://localhost:8081` (environment.ts), and these routes answer as that IdP with tokens signed by a key pair
 * generated per test run. Core.Api (`/v1`) is answered from in-memory data. Nothing here ships in the app (ADR 0020).
 */

const ISSUER = 'http://localhost:8081';
const CLIENT_ID = 'admin-console';
const KID = 'e2e-key';
const { privateKey, publicKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });

function b64url(input: string | Buffer): string {
  return Buffer.from(input).toString('base64url');
}

function signJwt(claims: Record<string, unknown>): string {
  const header = b64url(JSON.stringify({ alg: 'RS256', typ: 'JWT', kid: KID }));
  const body = b64url(JSON.stringify(claims));
  const signer = createSign('RSA-SHA256');
  signer.update(`${header}.${body}`);
  return `${header}.${body}.${signer.sign(privateKey).toString('base64url')}`;
}

export interface FakeUser {
  sub: string;
  email: string;
  role: 'viewer' | 'editor' | 'admin' | 'owner';
  tenant_id: string;
}

export const ADMIN: FakeUser = {
  sub: '00000000-0000-7000-8000-0000000000a2',
  email: 'admin@local.test',
  role: 'admin',
  tenant_id: '00000000-0000-7000-8000-000000000001',
};

/** Fakes the OIDC provider. Returns the access token the API fake expects as a bearer token. */
export async function fakeIdp(page: Page, user: FakeUser = ADMIN): Promise<{ accessToken: string }> {
  let nonce = '';
  const now = Math.floor(Date.now() / 1000);
  const accessToken = signJwt({ iss: ISSUER, aud: 'demoagent-api', sub: user.sub, tenant_id: user.tenant_id, role: user.role, iat: now, exp: now + 900 });
  const json = (route: Route, body: unknown) =>
    route.fulfill({ status: 200, contentType: 'application/json', headers: { 'Access-Control-Allow-Origin': '*' }, body: JSON.stringify(body) });

  await page.route(`${ISSUER}/**`, async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === 'OPTIONS') {
      return route.fulfill({
        status: 204,
        headers: { 'Access-Control-Allow-Origin': '*', 'Access-Control-Allow-Headers': '*', 'Access-Control-Allow-Methods': 'GET,POST' },
      });
    }
    switch (url.pathname) {
      case '/.well-known/openid-configuration':
        return json(route, {
          issuer: ISSUER,
          authorization_endpoint: `${ISSUER}/connect/authorize`,
          token_endpoint: `${ISSUER}/connect/token`,
          userinfo_endpoint: `${ISSUER}/connect/userinfo`,
          end_session_endpoint: `${ISSUER}/connect/endsession`,
          revocation_endpoint: `${ISSUER}/connect/revocation`,
          jwks_uri: `${ISSUER}/.well-known/openid-configuration/jwks`,
          response_types_supported: ['code'],
          code_challenge_methods_supported: ['S256'],
          id_token_signing_alg_values_supported: ['RS256'],
        });
      case '/.well-known/openid-configuration/jwks':
        return json(route, { keys: [{ ...publicKey.export({ format: 'jwk' }), kid: KID, use: 'sig', alg: 'RS256' }] });
      case '/connect/authorize': {
        expect(url.searchParams.get('code_challenge_method')).toBe('S256');
        expect(url.searchParams.get('client_id')).toBe(CLIENT_ID);
        nonce = url.searchParams.get('nonce') ?? '';
        const back = new URL(url.searchParams.get('redirect_uri') ?? '');
        back.searchParams.set('code', 'e2e-code');
        back.searchParams.set('state', url.searchParams.get('state') ?? '');
        back.searchParams.set('session_state', 'e2e');
        return route.fulfill({ status: 302, headers: { Location: back.toString() } });
      }
      case '/connect/token': {
        const form = new URLSearchParams(request.postData() ?? '');
        expect(form.get('grant_type')).toBe('authorization_code');
        expect(form.get('code')).toBe('e2e-code');
        expect(form.get('code_verifier')?.length ?? 0).toBeGreaterThan(40);
        const issued = Math.floor(Date.now() / 1000);
        const idToken = signJwt({
          iss: ISSUER,
          aud: CLIENT_ID,
          sub: user.sub,
          email: user.email,
          role: user.role,
          tenant_id: user.tenant_id,
          nonce,
          iat: issued,
          auth_time: issued,
          exp: issued + 900,
        });
        return json(route, { access_token: accessToken, id_token: idToken, token_type: 'Bearer', expires_in: 900, scope: 'openid profile email demoagent-api' });
      }
      case '/connect/revocation':
        return route.fulfill({ status: 200, headers: { 'Access-Control-Allow-Origin': '*' } });
      case '/connect/endsession':
        return route.fulfill({ status: 302, headers: { Location: url.searchParams.get('post_logout_redirect_uri') ?? '/' } });
      default:
        return route.fulfill({ status: 404 });
    }
  });
  return { accessToken };
}

/** Signs in through the login page and the fake IdP, ending on the Sessions page. */
export async function signIn(page: Page): Promise<void> {
  await page.goto('/');
  await expect(page).toHaveURL(/\/login$/);
  await page.getByTestId('sign-in').click();
  await expect(page).toHaveURL(/\/sessions$/);
  await expect(page.getByTestId('user')).toHaveText('admin@local.test (admin)');
}
