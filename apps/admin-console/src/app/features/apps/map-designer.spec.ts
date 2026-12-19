import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ForbiddenRule, MapPage, MapRequest, ProductMap } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import {
  diffCount,
  escapeRegex,
  isNeverPress,
  keyElements,
  mapDiff,
  neverPressRule,
  newFeature,
  newPage,
  removePage,
  renamePageKey,
} from './map-designer';
import { MapDesignerPage } from './map-designer.page';

const page = (key: string, title: string, elements: unknown[] = []): MapPage => ({
  page_key: key,
  url_pattern: `/${key}`,
  title,
  purpose: '',
  reach_steps: [],
  key_elements: elements as MapPage['key_elements'],
  screenshot_ref: null,
});

const base: MapRequest = {
  notes: null,
  pages: [page('home', 'Home', [{ role: 'button', name: 'Delete account' }, { role: 'link', name: 'Reports' }, 'junk']), page('reports', 'Reports')],
  features: [{ name: 'Reports', description: 'Sales', talking_points: ['Fast'], page_keys: ['reports'], audiences: null, priority: 2 }],
};

const rule = (pattern: ForbiddenRule['pattern'], enabled = true): ForbiddenRule => ({ id: 'r', kind: 'element', pattern, reason: 'x', enabled });

describe('map designer helpers', () => {
  it('reads key elements leniently and builds exact never-press rules', () => {
    const els = keyElements(base.pages[0] ?? page('x', 'x'));
    expect(els).toEqual([
      { role: 'button', name: 'Delete account', note: null },
      { role: 'link', name: 'Reports', note: null },
    ]);
    expect(keyElements({ ...page('x', 'x'), key_elements: null })).toEqual([]);
    expect(escapeRegex('a.b(c)')).toBe('a\\.b\\(c\\)');
    expect(neverPressRule({ role: 'button', name: 'Pay $5', note: null }, 'money')).toEqual({
      kind: 'element', pattern: { role: 'button', name_regex: '^Pay \\$5$' }, reason: 'money', enabled: null,
    });
  });

  it('matches element rules by role and name regex', () => {
    const del = { role: 'button', name: 'Delete account', note: null };
    expect(isNeverPress(del, [rule({ role: 'button', name_regex: '^Delete' })])).toBe(true);
    expect(isNeverPress(del, [rule({ role: 'link', name_regex: '^Delete' })])).toBe(false);
    expect(isNeverPress(del, [rule({ role: 'button', name_regex: '^Delete' }, false)])).toBe(false);
    expect(isNeverPress(del, [rule({ role: 'button' })])).toBe(true);
    expect(isNeverPress(del, [rule({ testid: 'x' })])).toBe(false);
    expect(isNeverPress(del, [rule({ name_regex: '(' })])).toBe(false);
    expect(isNeverPress(del, [{ ...rule({ role: 'button' }), kind: 'url' }])).toBe(false);
  });

  it('adds, renames and removes pages and features immutably', () => {
    expect(newPage(base.pages).page_key).toBe('page_3');
    expect(newPage([page('page_1', 'x')]).page_key).toBe('page_2');
    expect(newFeature('home', base.features)).toMatchObject({ name: 'New feature 2', page_keys: ['home'], priority: 3 });
    const renamed = renamePageKey(base, 'reports', 'reports.sales');
    expect(renamed.features[0]?.page_keys).toEqual(['reports.sales']);
    expect(base.features[0]?.page_keys).toEqual(['reports']);
    const removed = removePage(base, 'reports');
    expect(removed.pages.map((p) => p.page_key)).toEqual(['home']);
    expect(removed.features).toEqual([]);
  });

  it('diffs a draft against the published map', () => {
    const next: MapRequest = {
      ...base,
      pages: [...base.pages.slice(1), page('settings', 'Settings')],
      features: [{ ...base.features[0], priority: 5 } as MapRequest['features'][number], newFeature('settings', [])],
    };
    const diff = mapDiff(next, base);
    expect(diff).toEqual({
      pagesAdded: ['settings'],
      pagesRemoved: ['home'],
      pagesChanged: [],
      featuresAdded: ['New feature 1'],
      featuresRemoved: [],
      featuresChanged: ['Reports'],
    });
    expect(diffCount(diff)).toBe(4);
    expect(diffCount(mapDiff(base, base))).toBe(0);
  });
});

describe('MapDesignerPage', () => {
  let http: HttpTestingController;

  const draft: ProductMap = {
    ...base, id: 'm2', app_id: 'a1', version: 2, status: 'draft', source: 'manual', created_at: '2026-12-01T00:00:00Z',
    published_at: null, forbidden_rules: [rule({ role: 'link', name_regex: '^Reports$' })],
  };
  const summaries = [
    { id: 'm2', version: 2, status: 'draft', source: 'manual', notes: null, created_at: draft.created_at, published_at: null },
    { id: 'm1', version: 1, status: 'published', source: 'import', notes: null, created_at: draft.created_at, published_at: draft.created_at },
  ];

  async function create(role: Role) {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(MapDesignerPage);
    fixture.componentRef.setInput('appId', 'a1');
    fixture.componentRef.setInput('version', 2);
    fixture.detectChanges();
    http.expectOne('/v1/apps/a1/maps/2').flush(draft, { headers: { ETag: '"e2"' } });
    for (const req of http.match('/v1/apps/a1/maps')) req.flush(summaries);
    http.expectOne('/v1/apps/a1/maps/1').flush({ ...draft, id: 'm1', version: 1, status: 'published', features: [] });
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  afterEach(() => http.verify());

  function change(el: Element | null, value: string): void {
    if (!(el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement)) throw new Error('field missing');
    el.value = value;
    el.dispatchEvent(new Event('change'));
  }

  it('lists pages, shows element boxes with never-press state and the diff', async () => {
    const { el } = await create('admin');
    expect([...el.querySelectorAll('[data-testid="page-list"] li')].map(
        (li) => `${li.querySelector('strong')?.textContent ?? ''} ${li.querySelector('code')?.textContent ?? ''}`,
      )).toEqual(['Home home', 'Reports reports']);
    expect(el.querySelectorAll('[data-testid="element-boxes"] .box')).toHaveLength(2);
    expect(el.querySelector('[data-element="Reports"] [data-testid="never-press-chip"]')).not.toBeNull();
    expect(el.querySelector('[data-element="Delete account"] [data-testid="mark-never-press"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="diff-summary"]')?.textContent).toContain('1 change(s) vs published');
    expect(el.querySelector('[data-testid="screenshot"]')?.textContent).toContain('No screenshot preview yet');
  });

  it('marks an element never-press through the forbidden-rules API', async () => {
    const { fixture, el } = await create('admin');
    el.querySelector<HTMLButtonElement>('[data-element="Delete account"] [data-testid="mark-never-press"]')?.click();
    await fixture.whenStable();
    const reason = el.querySelector<HTMLInputElement>('[data-testid="never-press-reason"]');
    if (!reason) throw new Error('reason missing');
    reason.value = 'Destructive';
    reason.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector<HTMLButtonElement>('[data-testid="never-press-confirm"]')?.click();
    const post = http.expectOne('/v1/apps/a1/forbidden-rules');
    expect(post.request.body).toEqual({ kind: 'element', pattern: { role: 'button', name_regex: '^Delete account$' }, reason: 'Destructive', enabled: null });
    post.flush(rule({ role: 'button', name_regex: '^Delete account$' }));
    await fixture.whenStable();
    expect(el.querySelector('[data-element="Delete account"] [data-testid="never-press-chip"]')).not.toBeNull();
  });

  it('shows a rule error from the API', async () => {
    const { fixture, el } = await create('admin');
    el.querySelector<HTMLButtonElement>('[data-testid="mark-never-press"]')?.click();
    await fixture.whenStable();
    const reason = el.querySelector<HTMLInputElement>('[data-testid="never-press-reason"]');
    if (!reason) throw new Error('reason missing');
    reason.value = 'x';
    reason.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector<HTMLButtonElement>('[data-testid="never-press-confirm"]')?.click();
    http.expectOne('/v1/apps/a1/forbidden-rules').flush({ title: 'Forbidden', status: 403 }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(el.textContent).toContain('Forbidden');
  });

  it('edits page fields and features and saves the draft with If-Match', async () => {
    const { fixture, el } = await create('editor');
    expect(el.querySelector('[data-testid="mark-never-press"]')).toBeNull();
    el.querySelectorAll<HTMLButtonElement>('[data-testid="page-list"] button')[1]?.click();
    await fixture.whenStable();
    change(el.querySelector('[data-testid="page-key"]'), 'reports.sales');
    change(el.querySelector('[data-testid="feature-points"]'), 'Fast\n\nExports CSV');
    el.querySelector<HTMLButtonElement>('[data-testid="add-feature"]')?.click();
    el.querySelector<HTMLButtonElement>('[data-testid="add-page"]')?.click();
    await fixture.whenStable();
    change(el.querySelector('[data-testid="page-title"]'), 'Settings');
    change(el.querySelector('[data-testid="new-element-name"]'), 'Save');
    el.querySelector<HTMLInputElement>('[data-testid="new-element-name"]')?.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector<HTMLButtonElement>('[data-testid="add-element"]')?.click();
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="diff"]')?.textContent).toContain('Pages added: reports.sales, page_3');

    el.querySelector<HTMLButtonElement>('[data-testid="save"]')?.click();
    const put = http.expectOne('/v1/apps/a1/maps/2');
    expect(put.request.headers.get('If-Match')).toBe('"e2"');
    const body = put.request.body as MapRequest;
    expect(body.pages.map((p) => p.page_key)).toEqual(['home', 'reports.sales', 'page_3']);
    expect(body.pages[2]).toMatchObject({ title: 'Settings', key_elements: [{ role: 'button', name: 'Save' }] });
    expect(body.features.map((f) => [f.name, f.page_keys, f.talking_points])).toEqual([
      ['Reports', ['reports.sales'], ['Fast', 'Exports CSV']],
      ['New feature 2', ['reports.sales'], []],
    ]);
    put.flush({ ...draft, ...body }, { headers: { ETag: '"e3"' } });
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="notice"]')?.textContent).toBe('Draft saved.');
  });

  it('removes features and pages', async () => {
    const { fixture, el } = await create('editor');
    el.querySelectorAll<HTMLButtonElement>('[data-testid="page-list"] button')[1]?.click();
    await fixture.whenStable();
    [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent.includes('Remove feature'))?.click();
    await fixture.whenStable();
    expect(el.textContent).toContain('No features on this page.');
    el.querySelector<HTMLButtonElement>('[data-testid="remove-page"]')?.click();
    await fixture.whenStable();
    expect(el.querySelectorAll('[data-testid="page-list"] li')).toHaveLength(1);
  });

  it('is read-only for viewers', async () => {
    const { el } = await create('viewer');
    expect(el.querySelector('[data-testid="save"]')).toBeNull();
    expect(el.querySelector('[data-testid="add-page"]')).toBeNull();
    expect(el.querySelector<HTMLInputElement>('[data-testid="page-title"]')?.readOnly).toBe(true);
  });
});
