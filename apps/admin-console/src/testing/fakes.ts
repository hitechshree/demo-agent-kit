import { computed, signal } from '@angular/core';
import { AdminUser, Role, roleAtLeast } from '../app/core/auth/roles';
import { SessionSummary } from '../app/core/api/api.models';

/** Stand-in for AuthService with a fixed role (null = signed out). */
export function fakeAuth(role: Role | null) {
  const user = signal<AdminUser | null>(
    role === null ? null : { sub: 'u1', email: 'admin@local.test', role, tenantId: 't1' },
  );
  return {
    user,
    isAuthenticated: computed(() => user() !== null),
    can: (minimum: Role) => roleAtLeast(user()?.role, minimum),
    login: () => undefined,
    logout: () => undefined,
  };
}

export function session(overrides: Partial<SessionSummary> = {}): SessionSummary {
  return {
    id: 's1',
    app_id: 'a1',
    channel: 'widget',
    status: 'ended',
    language: 'en',
    requested_at: '2026-12-01T10:00:00Z',
    started_at: '2026-12-01T10:00:00Z',
    ended_at: '2026-12-01T10:05:00Z',
    end_reason: 'visitor_left',
    duration_s: 300,
    lead_score: 'hot',
    visitor: { id: 'v1', name: 'Priya', email: 'p***@acme.com', company: 'Acme' },
    ...overrides,
  };
}
