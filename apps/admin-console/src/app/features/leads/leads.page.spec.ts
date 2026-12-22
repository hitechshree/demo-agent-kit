import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Lead } from '../../core/api/api.models';
import { LeadsPage } from './leads.page';

const lead: Lead = {
  visitor_id: 'v1', name: 'Priya', email: 'priya@acme.test', company: 'Acme', role: 'VP Sales',
  first_seen_at: '2026-12-01T00:00:00Z', last_seen_at: '2026-12-02T00:00:00Z', sessions_count: 2, latest_session_id: 's9',
  lead_score: 'hot', next_step: 'Book a call', brief_at: '2026-12-02T00:00:00Z', crm_sync_status: 'pending',
};

describe('LeadsPage', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('lists leads with the latest brief and searches', async () => {
    const fixture = TestBed.createComponent(LeadsPage);
    fixture.detectChanges();
    http.expectOne('/v1/leads').flush([lead, { ...lead, visitor_id: 'v2', name: null, email: null, latest_session_id: null, lead_score: null }]);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    const table = el.querySelector('[data-testid="leads"]');
    expect(table?.textContent).toContain('Book a call');
    expect(table?.textContent).toContain('Anonymous');
    expect(table?.querySelector('a')?.getAttribute('href')).toBe('/sessions/s9');

    const q = el.querySelector<HTMLInputElement>('[data-testid="lead-q"]');
    if (!q) throw new Error('search missing');
    q.value = 'acme';
    q.dispatchEvent(new Event('input'));
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/leads?q=acme').flush([]);
    await fixture.whenStable();
    expect(el.textContent).toContain('No leads match.');
  });

  it('shows errors', async () => {
    const fixture = TestBed.createComponent(LeadsPage);
    fixture.detectChanges();
    http.expectOne('/v1/leads').flush({ title: 'Nope', status: 500 }, { status: 500, statusText: 'Error' });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Nope');
  });
});
