import { Injectable, computed, inject } from '@angular/core';
import { Router } from '@angular/router';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { Observable, catchError, finalize, map, of, shareReplay, timeout } from 'rxjs';
import { AdminUser, Role, roleAtLeast, toAdminUser } from './roles';

/** A silent refresh that does not answer in this time counts as failed (no silent renew page or refresh token yet). */
export const REFRESH_TIMEOUT_MS = 10_000;

/** The signed-in console user as signals, on top of the OIDC library. */
@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly oidc = inject(OidcSecurityService);
  private readonly router = inject(Router);
  private refreshing: Observable<boolean> | null = null;

  readonly isAuthenticated = computed(() => this.oidc.authenticated().isAuthenticated);
  readonly user = computed<AdminUser | null>(() =>
    this.isAuthenticated() ? toAdminUser(this.oidc.userData().userData) : null,
  );

  can(minimum: Role): boolean {
    return roleAtLeast(this.user()?.role, minimum);
  }

  login(): void {
    this.oidc.authorize();
  }

  logout(): void {
    this.oidc.logoffAndRevokeTokens().subscribe({ error: () => this.oidc.logoffLocal() });
  }

  /**
   * Tries one silent token refresh. Emits true when a fresh token is available, false otherwise (never errors).
   * Concurrent callers share the same attempt.
   */
  refreshSession(): Observable<boolean> {
    this.refreshing ??= this.oidc.forceRefreshSession().pipe(
      timeout(REFRESH_TIMEOUT_MS),
      map((result) => result?.isAuthenticated === true),
      catchError(() => of(false)),
      finalize(() => (this.refreshing = null)),
      shareReplay({ bufferSize: 1, refCount: false }),
    );
    return this.refreshing;
  }

  /** The session can no longer be used: forget the tokens locally and go to the sign-in page. */
  sessionExpired(): void {
    this.oidc.logoffLocal();
    void this.router.navigate(['/login']);
  }
}
