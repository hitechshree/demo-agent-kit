/**
 * Build-time configuration. The API is called same-origin under `/v1`: `ng serve` proxies it (proxy.conf.json) and
 * the nginx image proxies it to the Gateway, so the Gateway needs no CORS rule for the console.
 * `authority` is the OIDC issuer as the browser sees it (local: the fake-idp container on port 8081).
 */
export const environment = {
  apiBase: '/v1',
  oidc: {
    authority: 'http://localhost:8081',
    clientId: 'admin-console',
    scope: 'openid profile email demoagent-api',
  },
} as const;
