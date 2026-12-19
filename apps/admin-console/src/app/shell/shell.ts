import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatListModule } from '@angular/material/list';
import { MatSidenavModule } from '@angular/material/sidenav';
import { MatToolbarModule } from '@angular/material/toolbar';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthService } from '../core/auth/auth.service';
import { UsageBanner } from '../features/usage/usage-banner';

/** Screens built so far, in the sidebar order of 06-frontend.md 3.1 (Usage & billing sits under Settings there). */
export const NAV = [
  { path: '/live', label: 'Live' },
  { path: '/sessions', label: 'Sessions' },
  { path: '/apps', label: 'Apps' },
  { path: '/knowledge', label: 'Knowledge' },
  { path: '/personas', label: 'Personas' },
  { path: '/usage', label: 'Usage & billing' },
] as const;

/** Signed-in layout: left sidebar, toolbar with the user and role, routed content. */
@Component({
  selector: 'da-shell',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    MatButtonModule,
    MatListModule,
    MatSidenavModule,
    MatToolbarModule,
    RouterLink,
    RouterLinkActive,
    RouterOutlet,
    UsageBanner,
  ],
  template: `
    <mat-sidenav-container class="container">
      <mat-sidenav mode="side" opened class="nav">
        <div class="brand">Demo Agent</div>
        <mat-nav-list>
          @for (item of nav; track item.path) {
            <a mat-list-item [routerLink]="item.path" routerLinkActive #rla="routerLinkActive" [activated]="rla.isActive">
              {{ item.label }}
            </a>
          }
        </mat-nav-list>
      </mat-sidenav>
      <mat-sidenav-content>
        <mat-toolbar class="bar">
          <span class="spacer"></span>
          <span data-testid="user">{{ who() }}</span>
          <button mat-button (click)="auth.logout()" i18n>Sign out</button>
        </mat-toolbar>
        <main class="content"><da-usage-banner /><router-outlet /></main>
      </mat-sidenav-content>
    </mat-sidenav-container>
  `,
  styles: `
    .container { height: 100vh; }
    .nav { width: 200px; }
    .brand { font-weight: 600; padding: 16px; }
    .bar { gap: 12px; }
    .spacer { flex: 1; }
    .content { padding: 16px 24px; }
  `,
})
export class Shell {
  protected readonly auth = inject(AuthService);
  protected readonly nav = NAV;
  protected readonly who = computed(() => {
    const u = this.auth.user();
    return u ? `${u.email ?? u.sub} (${u.role})` : '';
  });
}
