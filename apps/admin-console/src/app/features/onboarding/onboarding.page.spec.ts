import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { OnboardingStatus, TargetApp } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { formatDuration } from '../../shared/duration';
import { fakeAuth } from '../../../testing/fakes';
import { nextStep, timeToLive, widgetSnippet } from './onboarding.model';
import { OnboardingPage } from './onboarding.page';
import { parseMapDocument } from './onboarding.store';

const app: TargetApp = {
  id: 'a1', name: 'Fixture CRM', base_url: 'https://crm.test', url_allowlist: ['https://crm.test/**'],
  login_method: 'password', reset_method: 'none', reset_hook_url: null, zoom_percent: 100, viewport_width: 1280,
  viewport_height: 800, status: 'draft', has_credentials: false, created_at: '2026-12-01T00:00:00Z', updated_at: '2026-12-01T00:00:00Z',
};

function status(overrides: Partial<OnboardingStatus> = {}, done: string[] = ['app']): OnboardingStatus {
  const keys = ['app', 'credentials', 'map', 'persona', 'knowledge', 'widget'] as const;
  return {
    app_id: 'a1', started_at: '2026-12-01T00:00:00Z', live_at: null, time_to_live_s: null, elapsed_s: 3 * 3600,
    completed_steps: done.length, total_steps: 6,
    steps: keys.map((key) => ({ key, done: done.includes(key), done_at: null, detail: `${key} detail` })),
    ...overrides,
  };
}

describe('onboarding model', () => {
  it('formats durations compactly', () => {
    expect(formatDuration(30)).toBe('30 s');
    expect(formatDuration(240)).toBe('4 min');
    expect(formatDuration(3600)).toBe('1 h');
    expect(formatDuration(5 * 3600 + 12 * 60)).toBe('5 h 12 min');
    expect(formatDuration(86_400)).toBe('1 d');
    expect(formatDuration(2 * 86_400 + 3 * 3600)).toBe('2 d 3 h');
    expect(formatDuration(-5)).toBe('0 s');
  });

  it('tracks time to live against the one-working-day target', () => {
    expect(timeToLive(status())).toEqual({ live: false, seconds: 3 * 3600, withinTarget: true, pct: 38 });
    expect(timeToLive(status({ live_at: '2026-12-02T00:00:00Z', time_to_live_s: 24 * 3600 }))).toEqual({
      live: true, seconds: 24 * 3600, withinTarget: false, pct: 100,
    });
  });

  it('finds the next open step and builds the widget tag', () => {
    expect(nextStep(status())).toBe('credentials');
    expect(nextStep(status({}, ['app', 'credentials', 'map', 'persona', 'knowledge', 'widget']))).toBeNull();
    expect(widgetSnippet('a1', null)).toContain('data-app="a1"');
    expect(widgetSnippet('a1', 'pk_test_x')).toContain('data-key="pk_test_x"');
  });

  it('parses map documents without throwing', () => {
    expect(parseMapDocument('{"format_version":1}').value).toEqual({ format_version: 1 });
    expect(parseMapDocument('[1]').error).toContain('JSON object');
    expect(parseMapDocument('{').error).not.toBeNull();
  });
});

describe('OnboardingPage', () => {
  let http: HttpTestingController;

  function create(role: Role, appId?: string) {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([{ path: 'onboarding/:appId', children: [] }]),
        { provide: AuthService, useValue: fakeAuth(role) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(OnboardingPage);
    if (appId) fixture.componentRef.setInput('appId', appId);
    fixture.detectChanges();
    return fixture;
  }

  afterEach(() => http.verify());

  it('shows the checklist, progress and tracker, and stores credentials', async () => {
    const fixture = create('admin');
    http.expectOne('/v1/settings/tenant').flush({ widget_key: 'pk_test_k' });
    http.expectOne('/v1/apps').flush([app]);
    http.expectOne('/v1/apps/a1/onboarding').flush(status());
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="progress"]')?.textContent).toContain('1 of 6 steps done');
    expect(el.querySelector('[data-testid="time-to-live"]')?.textContent).toContain('3 h since the app was created');
    expect(el.querySelectorAll('[data-testid="checklist"] li')).toHaveLength(6);

    const user = el.querySelector<HTMLInputElement>('[data-testid="cred-username"]');
    const pass = el.querySelector<HTMLInputElement>('[data-testid="cred-password"]');
    if (!user || !pass) throw new Error('credentials form missing');
    user.value = 'demo';
    user.dispatchEvent(new Event('input'));
    pass.value = 'pw';
    pass.dispatchEvent(new Event('input'));
    el.querySelector<HTMLButtonElement>('[data-testid="cred-save"]')?.click();
    const put = http.expectOne('/v1/apps/a1/credentials');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ username: 'demo', password: 'pw', totp_secret: null });
    put.flush(null, { status: 204, statusText: 'No Content' });
    http.expectOne('/v1/apps/a1/onboarding').flush(status({}, ['app', 'credentials']));
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="notice"]')?.textContent).toContain('Demo account stored.');
    // The credentials step collapses after saving; reopened, its fields are empty (never shown again).
    el.querySelector<HTMLButtonElement>('[data-step="credentials"] button.head')?.click();
    await fixture.whenStable();
    expect(el.querySelector<HTMLInputElement>('[data-testid="cred-username"]')?.value).toBe('');
    expect(el.querySelector<HTMLInputElement>('[data-testid="cred-password"]')?.value).toBe('');
  });

  it('creates the first app when there is none', async () => {
    const fixture = create('admin');
    http.expectOne('/v1/settings/tenant').flush({ title: 'Forbidden', status: 403 }, { status: 403, statusText: 'Forbidden' });
    http.expectOne('/v1/apps').flush([]);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    const name = el.querySelector<HTMLInputElement>('[data-testid="app-name"]');
    const base = el.querySelector<HTMLInputElement>('[data-testid="app-base-url"]');
    if (!name || !base) throw new Error('create form missing');
    name.value = 'New CRM';
    name.dispatchEvent(new Event('input'));
    base.value = 'https://new.test/';
    base.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    el.querySelector<HTMLButtonElement>('[data-testid="create-app-submit"]')?.click();
    const post = http.expectOne('/v1/apps');
    expect(post.request.body).toMatchObject({ name: 'New CRM', base_url: 'https://new.test', url_allowlist: ['https://new.test/**'] });
    post.flush({ ...app, id: 'a2', name: 'New CRM' });
    http.expectOne('/v1/apps/a2/onboarding').flush(status({ app_id: 'a2' }));
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="notice"]')?.textContent).toContain('App "New CRM" created.');
  });

  it('imports a map document as a draft and links to it', async () => {
    const fixture = create('editor', 'a1');
    http.expectOne('/v1/apps').flush([app]);
    http.expectOne('/v1/apps/a1/onboarding').flush(status({}, ['app', 'credentials']));
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="credentials-form"]')).toBeNull();
    const text = el.querySelector<HTMLTextAreaElement>('[data-testid="map-import-text"]');
    if (!text) throw new Error('import box missing');

    text.value = '{ broken';
    text.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    el.querySelector<HTMLButtonElement>('[data-testid="map-import"]')?.click();
    await fixture.whenStable();
    expect(el.textContent).toContain('Invalid map document');

    text.value = '{"format_version":1,"pages":[]}';
    text.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    el.querySelector<HTMLButtonElement>('[data-testid="map-import"]')?.click();
    const post = http.expectOne('/v1/apps/a1/maps/import');
    expect(post.request.body).toEqual({ format_version: 1, pages: [] });
    post.flush({ map: { version: 2 }, report: { pages: 3, features: 4 } });
    http.expectOne('/v1/apps/a1/onboarding').flush(status({}, ['app', 'credentials']));
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="import-report"]')?.textContent).toContain('3 page(s), 4 feature(s).');
    expect(el.querySelector('[data-testid="import-report"] a')?.getAttribute('href')).toBe('/apps/a1/maps/2/visual');
  });

  it('shows API problems and the viewer view', async () => {
    const fixture = create('viewer');
    http.expectOne('/v1/apps').flush([app]);
    http.expectOne('/v1/apps/a1/onboarding').flush({ title: 'Target app not found', status: 404 }, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('Target app not found');
    expect(el.querySelector('[data-testid="new-app"]')).toBeNull();
  });
});
