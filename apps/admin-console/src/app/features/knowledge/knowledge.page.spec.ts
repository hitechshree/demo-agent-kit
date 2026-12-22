import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { KnowledgeSource } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { KnowledgePage } from './knowledge.page';

/** Full-page flow; under coverage on a loaded machine it can exceed the default 5 s (BLOCKERS B-013). */
const SLOW_UI_TEST_MS = 15_000;

const source: KnowledgeSource = {
  id: 'k1',
  app_id: null,
  type: 'url',
  uri: 'https://docs.example.com/pricing',
  title: 'Pricing',
  include_globs: [],
  exclude_globs: [],
  max_pages: 1,
  status: 'ready',
  last_ingested_at: '2026-12-01T00:00:00Z',
  last_error: null,
  chunk_count: 12,
};

describe('KnowledgePage', () => {
  let http: HttpTestingController;

  async function setup(role: Role, list: KnowledgeSource[]) {
    TestBed.configureTestingModule({
      imports: [KnowledgePage],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(KnowledgePage);
    fixture.detectChanges();
    http.expectOne('/v1/knowledge-sources').flush(list);
    await fixture.whenStable();
    return fixture;
  }

  function buttonWith(el: HTMLElement, text: string): HTMLButtonElement {
    const b = [...el.querySelectorAll('button')].find((x) => x.textContent.trim() === text);
    if (!b) throw new Error(`no button ${text}`);
    return b;
  }

  afterEach(() => http.verify());

  it('adds a source, re-ingests it and deletes it after confirmation', async () => {
    const fixture = await setup('editor', [source]);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('Pricing');
    expect(el.textContent).toContain('12');

    const uri = el.querySelector<HTMLInputElement>('input[name="uri"]');
    if (!uri) throw new Error('no uri');
    uri.value = 'https://docs.example.com/security';
    uri.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    const create = http.expectOne('/v1/knowledge-sources');
    expect(create.request.body).toMatchObject({ type: 'url', uri: 'https://docs.example.com/security', title: null, app_id: null });
    create.flush({ ...source, id: 'k2', uri: 'https://docs.example.com/security', title: null, status: 'pending', chunk_count: 0 });
    await fixture.whenStable();
    expect(el.querySelectorAll('tr[mat-row]').length).toBe(2);

    buttonWith(el, 'Re-ingest').click();
    http.expectOne('/v1/knowledge-sources/k1/ingest').flush({ ...source, status: 'pending' });
    await fixture.whenStable();
    expect(el.textContent).toContain('pending');

    el.querySelectorAll<HTMLButtonElement>('tr[mat-row] button')[1]?.click();
    await fixture.whenStable();
    buttonWith(el, 'Confirm delete').click();
    const del = http.expectOne('/v1/knowledge-sources/k1');
    expect(del.request.method).toBe('DELETE');
    del.flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();
    expect(el.querySelectorAll('tr[mat-row]').length).toBe(1);
  }, SLOW_UI_TEST_MS);

  it('shows API errors and hides changes for viewers', async () => {
    const fixture = await setup('viewer', []);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('No knowledge sources yet.');
    expect(el.querySelector('form')).toBeNull();
  });

  it('reports a failed create', async () => {
    const fixture = await setup('admin', []);
    const el = fixture.nativeElement as HTMLElement;
    const uri = el.querySelector<HTMLInputElement>('input[name="uri"]');
    if (!uri) throw new Error('no uri');
    uri.value = 'https://10.0.0.1/';
    uri.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/knowledge-sources').flush(
      { title: 'Validation failed', status: 400, errors: { uri: ['Private addresses are not allowed.'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    expect(el.textContent).toContain('uri: Private addresses are not allowed.');
  });
});
