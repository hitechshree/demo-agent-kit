import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { LinkSummary } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { linkLabel, linkState } from './links.model';
import { LinksPage } from './links.page';

const link = (overrides: Partial<LinkSummary> = {}): LinkSummary => ({
  id: 'l1', app_id: 'a1', prefill: { name: 'Priya', company: 'Acme', email: 'priya@acme.test' },
  created_at: '2026-12-01T00:00:00Z', expires_at: '2099-01-01T00:00:00Z', max_uses: 5, uses: 1, ...overrides,
});

describe('links model', () => {
  it('derives state and label', () => {
    const now = new Date('2026-12-10T00:00:00Z');
    expect(linkState(link(), now)).toBe('active');
    expect(linkState(link({ uses: 5 }), now)).toBe('used up');
    expect(linkState(link({ expires_at: '2026-12-09T00:00:00Z' }), now)).toBe('expired');
    expect(linkLabel(link())).toBe('Priya (Acme)');
    expect(linkLabel(link({ prefill: { email: 'x@y.test' } }))).toBe('x@y.test');
    expect(linkLabel(link({ prefill: {} }))).toBe('Anyone with the link');
  });
});

describe('LinksPage', () => {
  let http: HttpTestingController;

  async function create(role: Role) {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(LinksPage);
    fixture.detectChanges();
    http.expectOne('/v1/apps').flush([{ id: 'a1', name: 'Fixture CRM' }]);
    http.expectOne('/v1/links?app_id=a1').flush([link()]);
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  afterEach(() => {
    http.verify();
    vi.restoreAllMocks();
  });

  function type(el: HTMLElement, testid: string, value: string): void {
    const input = el.querySelector<HTMLInputElement>(`[data-testid="${testid}"]`);
    if (!input) throw new Error(`${testid} missing`);
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  it('lists links and creates a personal link shown once', async () => {
    const { fixture, el } = await create('editor');
    expect(el.querySelector('[data-testid="links"]')?.textContent).toContain('Priya (Acme)');
    expect(el.querySelector('[data-testid="links"]')?.textContent).toContain('1 / 5');

    type(el, 'link-name', 'Raj');
    type(el, 'link-company', 'Beta');
    await fixture.whenStable();
    el.querySelector<HTMLButtonElement>('[data-testid="link-create"]')?.click();
    const post = http.expectOne('/v1/links');
    expect(post.request.body).toEqual({
      app_id: 'a1',
      prefill: { name: 'Raj', email: null, company: 'Beta', role: null, reason_contacted: null },
      expires_in_days: 14,
      max_uses: 5,
    });
    post.flush({ id: 'l2', url: 'https://demo.test/d/t/tok', token_shown_once: true, expires_at: '2099-01-01T00:00:00Z', max_uses: 5 });
    http.expectOne('/v1/links?app_id=a1').flush([link(), link({ id: 'l2', prefill: { name: 'Raj', company: 'Beta' } })]);
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="created-link"]')?.textContent).toContain('https://demo.test/d/t/tok');

    const write = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: write }, configurable: true });
    el.querySelector<HTMLButtonElement>('[data-testid="copy-link"]')?.click();
    await fixture.whenStable();
    expect(write).toHaveBeenCalledWith('https://demo.test/d/t/tok');
    expect(el.querySelector('[data-testid="copy-link"]')?.textContent).toContain('Copied');
  }, 15_000); // several Material form fields; slow on a loaded runner.

  it('uploads a bulk CSV and downloads the result', async () => {
    const { fixture, el } = await create('admin');
    const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:x');
    vi.spyOn(URL, 'revokeObjectURL').mockReturnValue(undefined);
    const input = el.querySelector<HTMLInputElement>('[data-testid="bulk-file"]');
    if (!input) throw new Error('file input missing');
    const file = new File(['name,email\nA,a@b.test\n'], 'leads.csv', { type: 'text/csv' });
    Object.defineProperty(input, 'files', { value: { item: () => file, length: 1 } });
    input.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    el.querySelector<HTMLButtonElement>('[data-testid="bulk-create"]')?.click();
    const post = http.expectOne('/v1/links/bulk');
    const form = post.request.body as FormData;
    expect(form.get('app_id')).toBe('a1');
    expect(form.get('expires_in_days')).toBe('14');
    post.flush(new Blob(['name,url\r\nA,https://demo.test/d/x\r\n']));
    http.expectOne('/v1/links?app_id=a1').flush([]);
    await fixture.whenStable();
    expect(createUrl).toHaveBeenCalled();
    expect(el.querySelector('[data-testid="bulk-done"]')?.textContent).toContain('leads.csv');
    expect(el.textContent).toContain('No links for this app yet.');
  });

  it('shows create errors', async () => {
    const { fixture, el } = await create('editor');
    el.querySelector<HTMLButtonElement>('[data-testid="link-create"]')?.click();
    http.expectOne('/v1/links').flush(
      { title: 'Invalid', status: 400, errors: { max_uses: ['max_uses must be 1-100.'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    expect(el.textContent).toContain('max_uses: max_uses must be 1-100.');
  });
});
