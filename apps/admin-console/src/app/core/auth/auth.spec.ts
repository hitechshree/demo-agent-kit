import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { of, throwError } from 'rxjs';
import { provideOidc } from './auth.config';
import { authGuard, roleGuard } from './auth.guard';
import { AuthService } from './auth.service';

@Component({ selector: 'da-stub', template: 'stub' })
class Stub {}

function fakeOidc(claims: Record<string, unknown> | null) {
  return {
    authenticated: signal({ isAuthenticated: claims !== null, allConfigsAuthenticated: [] }),
    userData: signal({ userData: claims, allUserData: [] }),
    authorize: vi.fn(),
    logoffAndRevokeTokens: vi.fn(() => of(null)),
    logoffLocal: vi.fn(),
  };
}

const adminClaims = { sub: 'u1', tenant_id: 't1', role: 'admin', email: 'admin@local.test' };

describe('AuthService and guards', () => {
  function setup(claims: Record<string, unknown> | null) {
    const oidc = fakeOidc(claims);
    TestBed.configureTestingModule({
      providers: [
        { provide: OidcSecurityService, useValue: oidc },
        provideRouter([
          { path: 'login', component: Stub },
          { path: 'sessions', component: Stub },
          { path: 'private', component: Stub, canActivate: [authGuard] },
          { path: 'admin', component: Stub, canActivate: [roleGuard('admin')] },
          { path: 'owner', component: Stub, canActivate: [roleGuard('owner')] },
        ]),
      ],
    });
    return { oidc, auth: TestBed.inject(AuthService), router: TestBed.inject(Router) };
  }

  it('exposes the signed-in user and role checks', () => {
    const { auth, oidc } = setup(adminClaims);
    expect(auth.user()).toEqual({ sub: 'u1', tenantId: 't1', role: 'admin', email: 'admin@local.test' });
    expect(auth.can('editor')).toBe(true);
    expect(auth.can('owner')).toBe(false);
    auth.login();
    expect(oidc.authorize).toHaveBeenCalled();
    auth.logout();
    expect(oidc.logoffAndRevokeTokens).toHaveBeenCalled();
    expect(oidc.logoffLocal).not.toHaveBeenCalled();
  });

  it('falls back to a local logoff when revocation fails', () => {
    const { auth, oidc } = setup(adminClaims);
    oidc.logoffAndRevokeTokens.mockReturnValue(throwError(() => new Error('down')));
    auth.logout();
    expect(oidc.logoffLocal).toHaveBeenCalled();
  });

  it('treats a token without a console role as signed out', () => {
    const { auth } = setup({ sub: 'u1', tenant_id: 't1' });
    expect(auth.isAuthenticated()).toBe(true);
    expect(auth.user()).toBeNull();
  });

  it('routes by sign-in state and role', async () => {
    const { router } = setup(adminClaims);
    expect(await router.navigateByUrl('/private')).toBe(true);
    expect(router.url).toBe('/private');
    await router.navigateByUrl('/admin');
    expect(router.url).toBe('/admin');
    await router.navigateByUrl('/owner');
    expect(router.url).toBe('/sessions');
  });

  it('sends signed-out users to /login', async () => {
    const { router } = setup(null);
    await router.navigateByUrl('/private');
    expect(router.url).toBe('/login');
    await router.navigateByUrl('/admin');
    expect(router.url).toBe('/login');
  });

  it('configures OIDC code flow providers', () => {
    expect(provideOidc()).toBeTruthy();
  });
});
