import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { session } from '../../../testing/fakes';
import { SessionListPage } from './session-list.page';

/** Full-page flow; under coverage on a loaded machine it can exceed the default 5 s (BLOCKERS B-013). */
const SLOW_UI_TEST_MS = 15_000;

describe('SessionListPage', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [SessionListPage],
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('lists sessions, filters, pages with the cursor and exports CSV', async () => {
    const fixture = TestBed.createComponent(SessionListPage);
    fixture.detectChanges();
    http.expectOne('/v1/sessions?limit=50').flush({ items: [session()], next_cursor: 'c1' });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('Priya');
    expect(el.textContent).toContain('5:00');

    const more = [...el.querySelectorAll('button')].find((b) => b.textContent.includes('Load more'));
    more?.click();
    http.expectOne('/v1/sessions?limit=50&cursor=c1').flush({ items: [session({ id: 's2', visitor: null })], next_cursor: null });
    await fixture.whenStable();
    expect(el.querySelectorAll('tr[mat-row]').length).toBe(2);
    expect(el.textContent).toContain('Anonymous');

    const page = fixture.componentInstance;
    const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:x');
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => undefined);
    const exportButton = [...el.querySelectorAll('button')].find((b) => b.textContent.includes('Export CSV'));
    exportButton?.click();
    expect(page.lastExport()).toContain('Priya,Acme');
    expect(createUrl).toHaveBeenCalled();
    expect(revoke).toHaveBeenCalledWith('blob:x');

    const form = el.querySelector('form');
    const q = el.querySelector<HTMLInputElement>('input[name="q"]');
    if (!q || !form) throw new Error('missing form');
    q.value = 'acme';
    q.dispatchEvent(new Event('input'));
    form.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/sessions?limit=50&q=acme').flush({ items: [], next_cursor: null });
    await fixture.whenStable();
    expect(el.textContent).toContain('No sessions match these filters.');
  }, SLOW_UI_TEST_MS);

  it('shows API problems', async () => {
    const fixture = TestBed.createComponent(SessionListPage);
    fixture.detectChanges();
    http.expectOne('/v1/sessions?limit=50').flush({ title: 'Forbidden', status: 403 }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).querySelector('[role="alert"]')?.textContent).toContain('Forbidden');
  });
});
