import { ChangeDetectionStrategy, Component, effect, inject } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCardModule } from '@angular/material/card';
import { Router } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';

/** Sign-in page: starts the OIDC Authorization Code + PKCE flow. Signed-in users go straight to Sessions. */
@Component({
  selector: 'da-login-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule, MatCardModule],
  template: `
    <mat-card class="card">
      <mat-card-header><mat-card-title i18n>AI Demo Agent admin console</mat-card-title></mat-card-header>
      <mat-card-content>
        @if (auth.isAuthenticated() && auth.user() === null) {
          <p class="warn" i18n>Your account has no console role. Ask an owner to invite you.</p>
        }
        <p i18n>Sign in with your company account.</p>
      </mat-card-content>
      <mat-card-actions>
        <button mat-flat-button (click)="auth.login()" data-testid="sign-in" i18n>Sign in</button>
      </mat-card-actions>
    </mat-card>
  `,
  styles: `
    .card { max-width: 420px; margin: 15vh auto; }
    .warn { color: var(--mat-sys-error); }
  `,
})
export class LoginPage {
  protected readonly auth = inject(AuthService);
  private readonly router = inject(Router);

  constructor() {
    effect(() => {
      if (this.auth.user() !== null) void this.router.navigate(['/sessions']);
    });
  }
}
