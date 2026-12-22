import { Injectable, computed, inject } from '@angular/core';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { AdminUser, Role, roleAtLeast, toAdminUser } from './roles';

/** The signed-in console user as signals, on top of the OIDC library. */
@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly oidc = inject(OidcSecurityService);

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
}
