import { EnvironmentProviders } from '@angular/core';
import { LogLevel, provideAuth, withAppInitializerAuthCheck } from 'angular-auth-oidc-client';
import { environment } from '../../../environments/environment';

/**
 * OIDC Authorization Code + PKCE against the tenant IdP (03-api.md section 1). The access token is attached only to
 * same-origin API calls (`secureRoutes`). There is no test-only login path in the app: E2E tests fake the IdP over
 * the network (ADR 0020).
 */
export function provideOidc(): EnvironmentProviders {
  const origin = typeof window === 'undefined' ? 'http://localhost:4200' : window.location.origin;
  return provideAuth(
    {
      config: {
        authority: environment.oidc.authority,
        clientId: environment.oidc.clientId,
        scope: environment.oidc.scope,
        responseType: 'code',
        redirectUrl: `${origin}/`,
        postLogoutRedirectUri: `${origin}/login`,
        // No silent renew in v0: the fake IdP client has no refresh tokens and an iframe renew needs a silent-renew page.
        silentRenew: false,
        useRefreshToken: false,
        renewTimeBeforeTokenExpiresInSeconds: 60,
        autoUserInfo: false,
        triggerAuthorizationResultEvent: true,
        secureRoutes: [`${environment.apiBase}/`],
        logLevel: LogLevel.Warn,
      },
    },
    withAppInitializerAuthCheck(),
  );
}
