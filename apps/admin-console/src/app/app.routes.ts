import { Routes } from '@angular/router';
import { authGuard } from './core/auth/auth.guard';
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
    ],
  },
  { path: '**', redirectTo: '' },
];
