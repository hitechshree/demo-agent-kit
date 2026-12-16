import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { MapSummary, ProductMap } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { MapEditorPage } from './map-editor.page';

const page = {
  page_key: 'home',
  url_pattern: '/',
  title: 'Home',
  purpose: 'Start',
  reach_steps: [],
  key_elements: [],
  screenshot_ref: null,
};

function map(version: number, status: string, overrides: Partial<ProductMap> = {}): ProductMap {
  return {
    id: `m${version}`,
    app_id: 'a1',
    version,
    status,
    source: 'manual',
    notes: null,
    created_at: '2026-12-01T00:00:00Z',
    published_at: status === 'published' ? '2026-12-01T00:00:00Z' : null,
    pages: [page],
    features: [],
    forbidden_rules: [],
    ...overrides,
  };
}

function summary(m: ProductMap): MapSummary {
  return { id: m.id, version: m.version, status: m.status, source: m.source, notes: m.notes, created_at: m.created_at, published_at: m.published_at };
}

describe('MapEditorPage', () => {
  let http: HttpTestingController;

  async function setup(role: Role, loaded: ProductMap, versions: ProductMap[]) {
    TestBed.configureTestingModule({
      imports: [MapEditorPage],
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(MapEditorPage);
    fixture.componentRef.setInput('appId', 'a1');
    fixture.componentRef.setInput('version', String(loaded.version));
    fixture.detectChanges();
    http.expectOne(`/v1/apps/a1/maps/${loaded.version}`).flush(loaded, { headers: { ETag: '"e1"' } });
    http.expectOne('/v1/apps/a1/maps').flush(versions.map(summary));
    await fixture.whenStable();
    return fixture;
  }

  function type(fixture: { nativeElement: unknown }, text: string): void {
    const area = (fixture.nativeElement as HTMLElement).querySelector<HTMLTextAreaElement>('[data-testid="map-json"]');
    if (!area) throw new Error('no editor');
    area.value = text;
    area.dispatchEvent(new Event('input'));
  }

  function button(fixture: { nativeElement: unknown }, id: string): HTMLButtonElement {
    const b = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>(`[data-testid="${id}"]`);
    if (!b) throw new Error(`no ${id}`);
    return b;
  }

  afterEach(() => http.verify());

  it('shows inline errors, saves a draft with If-Match, then publishes', async () => {
    const fixture = await setup('admin', map(2, 'draft'), [map(2, 'draft'), map(1, 'published')]);
    const el = fixture.nativeElement as HTMLElement;
    expect(button(fixture, 'publish').disabled).toBe(false);
    expect(button(fixture, 'save').disabled).toBe(true);

    type(fixture, '{ "notes": null, "pages": [,] }');
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="issues"]')?.textContent).toContain('(json)');
    expect(button(fixture, 'save').disabled).toBe(true);
    expect(button(fixture, 'publish').disabled).toBe(true);

    type(fixture, JSON.stringify({ notes: 'v2', pages: [page], features: [] }));
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="issues"]')?.textContent).toContain('Valid');
    button(fixture, 'save').click();
    const put = http.expectOne('/v1/apps/a1/maps/2');
    expect(put.request.method).toBe('PUT');
    expect(put.request.headers.get('If-Match')).toBe('"e1"');
    expect(put.request.body).toEqual({ notes: 'v2', pages: [page], features: [] });
    put.flush(map(2, 'draft', { notes: 'v2' }), { headers: { ETag: '"e2"' } });
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="notice"]')?.textContent).toContain('Draft saved.');

    button(fixture, 'publish').click();
    const post = http.expectOne('/v1/apps/a1/maps/2/publish');
    expect(post.request.method).toBe('POST');
    post.flush(map(2, 'published', { notes: 'v2' }), { headers: { ETag: '"e3"' } });
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="map-status"]')?.textContent).toContain('published');
    expect(el.querySelector('[data-testid="notice"]')?.textContent).toContain('Version 2 published.');
  });

  it('saves edits to a published version as the next draft and navigates to it', async () => {
    const fixture = await setup('editor', map(3, 'published'), [map(3, 'published'), map(2, 'archived')]);
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="publish"]')).toBeNull();
    expect(button(fixture, 'save').textContent).toContain('Save as draft v4');
    type(fixture, JSON.stringify({ notes: 'next', pages: [page], features: [] }));
    await fixture.whenStable();
    button(fixture, 'save').click();
    const put = http.expectOne('/v1/apps/a1/maps/4');
    expect(put.request.headers.get('If-None-Match')).toBe('*');
    expect(put.request.headers.has('If-Match')).toBe(false);
    put.flush(map(4, 'draft', { notes: 'next' }), { status: 201, statusText: 'Created', headers: { ETag: '"e4"' } });
    await fixture.whenStable();
    expect(navigate).toHaveBeenCalledWith(['/apps', 'a1', 'maps', 4]);
  });

  it('maps publish rejections from the API onto the issue list', async () => {
    const fixture = await setup('owner', map(2, 'draft'), [map(2, 'draft')]);
    button(fixture, 'publish').click();
    http.expectOne('/v1/apps/a1/maps/2/publish').flush(
      { title: 'Map cannot be published', status: 400, errors: { 'playbooks.p1': ['Playbook uses unknown page_key: x.'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('Map cannot be published');
    expect(el.querySelector('[data-testid="issues"]')?.textContent).toContain('playbooks.p1');
  });

  it('is read-only for viewers and reveals syntax error lines', async () => {
    const fixture = await setup('viewer', map(1, 'published'), [map(1, 'published')]);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="save"]')).toBeNull();
    const area = el.querySelector<HTMLTextAreaElement>('[data-testid="map-json"]');
    expect(area?.readOnly).toBe(true);
    type(fixture, '{\n"notes": null,\n"pages": [,]\n}');
    await fixture.whenStable();
    el.querySelector<HTMLButtonElement>('[data-testid="issues"] button')?.click();
    expect(area?.selectionStart).toBe('{\n"notes": null,\n'.length);
  });

  it('shows load errors', async () => {
    TestBed.configureTestingModule({
      imports: [MapEditorPage],
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), { provide: AuthService, useValue: fakeAuth('admin') }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(MapEditorPage);
    fixture.componentRef.setInput('appId', 'a1');
    fixture.componentRef.setInput('version', '9');
    fixture.detectChanges();
    http.expectOne('/v1/apps/a1/maps/9').flush({ title: 'Map version not found', status: 404 }, { status: 404, statusText: 'Not Found' });
    expect(http.expectOne('/v1/apps/a1/maps').cancelled).toBe(true);
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Map version not found');
  });
});
