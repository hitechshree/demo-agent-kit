import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { TargetApp } from '../../core/api/api.models';
import { AppOverviewPage } from './app-overview.page';
import { AppsListPage } from './apps-list.page';

const app: TargetApp = {
  id: 'a1',
  name: 'Fixture CRM',
  base_url: 'http://localhost:4000',
  url_allowlist: ['http://localhost:4000/**'],
  login_method: 'password',
  reset_method: 'none',
  reset_hook_url: null,
  zoom_percent: 100,
  viewport_width: 1280,
  viewport_height: 800,
  status: 'ready',
  has_credentials: true,
  created_at: '2026-12-01T00:00:00Z',
  updated_at: '2026-12-01T00:00:00Z',
};

describe('Apps pages', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('lists apps and shows an empty state', async () => {
    const fixture = TestBed.createComponent(AppsListPage);
    fixture.detectChanges();
    http.expectOne('/v1/apps').flush([app]);
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Fixture CRM');

    const empty = TestBed.createComponent(AppsListPage);
    empty.detectChanges();
    http.expectOne('/v1/apps').flush([]);
    await empty.whenStable();
    expect((empty.nativeElement as HTMLElement).textContent).toContain('No target apps yet.');
  });

  it('shows list errors', async () => {
    const fixture = TestBed.createComponent(AppsListPage);
    fixture.detectChanges();
    http.expectOne('/v1/apps').flush({ title: 'Nope', status: 403 }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Nope');
  });

  it('shows the overview with allowlist chips and map versions', async () => {
    const fixture = TestBed.createComponent(AppOverviewPage);
    fixture.componentRef.setInput('appId', 'a1');
    fixture.detectChanges();
    http.expectOne('/v1/apps/a1').flush(app);
    http.expectOne('/v1/apps/a1/maps').flush([
      { id: 'm1', version: 1, status: 'published', source: 'import', notes: null, created_at: app.created_at, published_at: app.created_at },
    ]);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('http://localhost:4000/**');
    expect(el.textContent).toContain('(credentials stored)');
    expect(el.querySelector('[data-testid="map-versions"] a')?.getAttribute('href')).toBe('/apps/a1/maps/1');
  });

  it('shows an empty map state and errors on the overview', async () => {
    const fixture = TestBed.createComponent(AppOverviewPage);
    fixture.componentRef.setInput('appId', 'a1');
    fixture.detectChanges();
    http.expectOne('/v1/apps/a1').flush({ ...app, has_credentials: false });
    http.expectOne('/v1/apps/a1/maps').flush([]);
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('No product map yet.');

    const failing = TestBed.createComponent(AppOverviewPage);
    failing.componentRef.setInput('appId', 'zz');
    failing.detectChanges();
    http.expectOne('/v1/apps/zz').flush({ title: 'Target app not found', status: 404 }, { status: 404, statusText: 'Not Found' });
    expect(http.expectOne('/v1/apps/zz/maps').cancelled).toBe(true);
    await failing.whenStable();
    expect((failing.nativeElement as HTMLElement).textContent).toContain('Target app not found');
  });
});
