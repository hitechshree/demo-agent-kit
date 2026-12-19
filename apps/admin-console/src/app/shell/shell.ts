import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatListModule } from '@angular/material/list';
import { MatSidenavModule } from '@angular/material/sidenav';
import { MatToolbarModule } from '@angular/material/toolbar';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthService } from '../core/auth/auth.service';
import { Role } from '../core/auth/roles';
import { UsageBanner } from '../features/usage/usage-banner';

export interface NavItem {
  path: string;
  label: string;
  /** Lowest role that sees the item (the route guard and the API enforce the same). */
  minRole: Role;
}

/** Screens built so far, in the sidebar order of 06-frontend.md 3.1. */
export const NAV: readonly NavItem[] = [
  { path: '/onboarding', label: 'Onboarding', minRole: 'viewer' },
  { path: '/live', label: 'Live', minRole: 'viewer' },
  { path: '/sessions', label: 'Sessions', minRole: 'viewer' },
  { path: '/leads', label: 'Leads', minRole: 'viewer' },
  { path: '/meetings', label: 'Meetings', minRole: 'viewer' },
  { path: '/apps', label: 'Apps', minRole: 'viewer' },
  { path: '/knowledge', label: 'Knowledge', minRole: 'viewer' },
  { path: '/personas', label: 'Personas', minRole: 'viewer' },
  { path: '/links', label: 'Links', minRole: 'editor' },
  { path: '/usage', label: 'Usage & billing', minRole: 'viewer' },
  { path: '/settings', label: 'Settings', minRole: 'admin' },
  { path: '/audit-log', label: 'Audit log', minRole: 'admin' },
];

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
          @for (item of nav(); track item.path) {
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
  protected readonly nav = computed(() => NAV.filter((item) => this.auth.can(item.minRole)));
  protected readonly who = computed(() => {
    const u = this.auth.user();
    return u ? `${u.email ?? u.sub} (${u.role})` : '';
  });
}
