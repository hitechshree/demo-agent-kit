import { Routes } from '@angular/router';
import { authGuard, roleGuard } from './core/auth/auth.guard';
import { LoginPage } from './features/login/login.page';
import { Shell } from './shell/shell';

export const routes: Routes = [
  { path: 'login', component: LoginPage, title: 'Sign in' },
  {
    path: '',
    component: Shell,
    canActivate: [authGuard],
    canActivateChild: [authGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'sessions' },
      {
        path: 'onboarding',
        title: 'Onboarding',
        loadComponent: () => import('./features/onboarding/onboarding.page').then((m) => m.OnboardingPage),
      },
      {
        path: 'onboarding/:appId',
        title: 'Onboarding',
        loadComponent: () => import('./features/onboarding/onboarding.page').then((m) => m.OnboardingPage),
      },
      { path: 'live', title: 'Live', loadComponent: () => import('./features/live/live.page').then((m) => m.LivePage) },
      {
        path: 'sessions',
        title: 'Sessions',
        loadComponent: () => import('./features/sessions/session-list.page').then((m) => m.SessionListPage),
      },
      {
        path: 'sessions/:id',
        title: 'Session',
        loadComponent: () => import('./features/sessions/session-detail.page').then((m) => m.SessionDetailPage),
      },
      { path: 'apps', title: 'Apps', loadComponent: () => import('./features/apps/apps-list.page').then((m) => m.AppsListPage) },
      {
        path: 'apps/:appId',
        title: 'App',
        loadComponent: () => import('./features/apps/app-overview.page').then((m) => m.AppOverviewPage),
      },
      {
        path: 'apps/:appId/maps/:version',
        title: 'Product map',
        loadComponent: () => import('./features/apps/map-editor.page').then((m) => m.MapEditorPage),
      },
      {
        path: 'apps/:appId/maps/:version/visual',
        title: 'Product map',
        loadComponent: () => import('./features/apps/map-designer.page').then((m) => m.MapDesignerPage),
      },
      {
        path: 'knowledge',
        title: 'Knowledge',
        loadComponent: () => import('./features/knowledge/knowledge.page').then((m) => m.KnowledgePage),
      },
      {
        path: 'meetings',
        title: 'Meetings',
        loadComponent: () => import('./features/meetings/meetings.page').then((m) => m.MeetingsPage),
      },
      {
        path: 'meetings/calendar/callback',
        title: 'Connecting calendar',
        loadComponent: () => import('./features/meetings/calendar-callback.page').then((m) => m.CalendarCallbackPage),
      },
      {
        path: 'personas',
        title: 'Personas',
        loadComponent: () => import('./features/personas/personas.page').then((m) => m.PersonasPage),
      },
      {
        path: 'leads',
        title: 'Leads',
        loadComponent: () => import('./features/leads/leads.page').then((m) => m.LeadsPage),
      },
      {
        path: 'settings',
        title: 'Settings',
        canActivate: [roleGuard('admin')],
        loadComponent: () => import('./features/settings/settings.page').then((m) => m.SettingsPage),
      },
      {
        path: 'links',
        title: 'Links',
        canActivate: [roleGuard('editor')],
        loadComponent: () => import('./features/links/links.page').then((m) => m.LinksPage),
      },
      {
        path: 'usage',
        title: 'Usage & billing',
        loadComponent: () => import('./features/usage/usage.page').then((m) => m.UsagePage),
      },
      {
        path: 'audit-log',
        title: 'Audit log',
        canActivate: [roleGuard('admin')],
        loadComponent: () => import('./features/audit/audit.page').then((m) => m.AuditPage),
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
