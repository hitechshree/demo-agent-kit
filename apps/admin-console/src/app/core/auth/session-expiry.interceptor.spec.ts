import { HttpClient, HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { NEVER, Observable, Subject, of, throwError } from 'rxjs';
import { AuthService, REFRESH_TIMEOUT_MS } from './auth.service';
import { sessionExpiryInterceptor } from './session-expiry.interceptor';

@Component({ selector: 'da-stub', template: 'stub' })
class Stub {}

function setup(refresh: () => Observable<unknown>) {
  const oidc = {
    authenticated: signal({ isAuthenticated: true, allConfigsAuthenticated: [] }),
    userData: signal({ userData: null, allUserData: [] }),
    forceRefreshSession: vi.fn(refresh),
    logoffLocal: vi.fn(),
  };
  TestBed.configureTestingModule({
    providers: [
      { provide: OidcSecurityService, useValue: oidc },
      provideRouter([{ path: 'login', component: Stub }]),
      provideHttpClient(withInterceptors([sessionExpiryInterceptor])),
      provideHttpClientTesting(),
    ],
  });
  const router = TestBed.inject(Router);
  const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
  return {
    oidc,
    navigate,
    http: TestBed.inject(HttpClient),
    ctrl: TestBed.inject(HttpTestingController),
    auth: TestBed.inject(AuthService),
  };
}

const unauthorized = { status: 401, statusText: 'Unauthorized' };

describe('sessionExpiryInterceptor', () => {
  afterEach(() => vi.useRealTimers());

  it('refreshes the token once and retries the request after a 401', () => {
    const { oidc, http, ctrl, navigate } = setup(() => of({ isAuthenticated: true }));
    const next = vi.fn();
    http.get('/v1/apps').subscribe(next);
    ctrl.expectOne('/v1/apps').flush(null, unauthorized);
    ctrl.expectOne('/v1/apps').flush([{ id: 'a1' }]);
    expect(next).toHaveBeenCalledWith([{ id: 'a1' }]);
    expect(oidc.forceRefreshSession).toHaveBeenCalledTimes(1);
    expect(oidc.logoffLocal).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
    ctrl.verify();
  });

  it('signs out locally and goes to /login when the refresh fails', () => {
    const { oidc, http, ctrl, navigate } = setup(() => throwError(() => new Error('no refresh token')));
    const error = vi.fn();
    http.get('/v1/apps').subscribe({ error });
    ctrl.expectOne('/v1/apps').flush(null, unauthorized);
    expect((error.mock.calls[0]?.[0] as HttpErrorResponse).status).toBe(401);
    expect(oidc.logoffLocal).toHaveBeenCalledTimes(1);
    expect(navigate).toHaveBeenCalledWith(['/login']);
    ctrl.verify();
  });

  it('treats an unauthenticated refresh result as a failure', () => {
    const { oidc, http, ctrl } = setup(() => of({ isAuthenticated: false }));
    http.get('/v1/apps').subscribe({ error: () => undefined });
    ctrl.expectOne('/v1/apps').flush(null, unauthorized);
    expect(oidc.logoffLocal).toHaveBeenCalledTimes(1);
    ctrl.verify();
  });

  it('signs out when the retried request is still 401, without a second refresh', () => {
    const { oidc, http, ctrl, navigate } = setup(() => of({ isAuthenticated: true }));
    const error = vi.fn();
    http.get('/v1/apps').subscribe({ error });
    ctrl.expectOne('/v1/apps').flush(null, unauthorized);
    ctrl.expectOne('/v1/apps').flush(null, unauthorized);
    expect(error).toHaveBeenCalledTimes(1);
    expect(oidc.forceRefreshSession).toHaveBeenCalledTimes(1);
    expect(navigate).toHaveBeenCalledWith(['/login']);
    ctrl.verify();
  });

  it('passes other errors and non-API calls through untouched', () => {
    const { oidc, http, ctrl } = setup(() => of({ isAuthenticated: true }));
    const apiError = vi.fn();
    const idpError = vi.fn();
    http.get('/v1/apps').subscribe({ error: apiError });
    http.get('http://localhost:8081/connect/token').subscribe({ error: idpError });
    ctrl.expectOne('/v1/apps').flush(null, { status: 500, statusText: 'Server Error' });
    ctrl.expectOne('http://localhost:8081/connect/token').flush(null, unauthorized);
    expect((apiError.mock.calls[0]?.[0] as HttpErrorResponse).status).toBe(500);
    expect((idpError.mock.calls[0]?.[0] as HttpErrorResponse).status).toBe(401);
    expect(oidc.forceRefreshSession).not.toHaveBeenCalled();
    expect(oidc.logoffLocal).not.toHaveBeenCalled();
    ctrl.verify();
  });

  it('shares one refresh between concurrent 401s', () => {
    const refresh = new Subject<unknown>();
    const { oidc, http, ctrl } = setup(() => refresh);
    const a = vi.fn();
    const b = vi.fn();
    http.get('/v1/apps').subscribe(a);
    http.get('/v1/leads').subscribe(b);
    ctrl.expectOne('/v1/apps').flush(null, unauthorized);
    ctrl.expectOne('/v1/leads').flush(null, unauthorized);
    refresh.next({ isAuthenticated: true });
    refresh.complete();
    ctrl.expectOne('/v1/apps').flush(1);
    ctrl.expectOne('/v1/leads').flush(2);
    expect(a).toHaveBeenCalledWith(1);
    expect(b).toHaveBeenCalledWith(2);
    expect(oidc.forceRefreshSession).toHaveBeenCalledTimes(1);
    ctrl.verify();
  });

  it('gives up on a refresh that never answers', () => {
    vi.useFakeTimers();
    const { auth } = setup(() => NEVER);
    const result = vi.fn();
    auth.refreshSession().subscribe(result);
    vi.advanceTimersByTime(REFRESH_TIMEOUT_MS);
    expect(result).toHaveBeenCalledWith(false);
  });
});
