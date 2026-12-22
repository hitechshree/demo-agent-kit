import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { UsageCurrent } from './usage.api';
import { UsagePage, isMonth, saveBlob } from './usage.page';

function usage(overrides: Partial<UsageCurrent> = {}): UsageCurrent {
  return {
    month: '2026-12',
    plan: 'starter',
    minutes_used: 250,
    allowance: 300,
    pct: 83,
    alert_level: 'warning',
    hard_stop: false,
    blocked: false,
    sessions: 9,
    cost_usd: 1.5,
    alert_80_sent_at: '2026-12-10T09:00:00Z',
    ...overrides,
  };
}

describe('UsagePage', () => {
  let http: HttpTestingController;
  let fixture: ComponentFixture<UsagePage>;

  async function setup(role: Role, current: UsageCurrent | 'error' = usage()) {
    TestBed.configureTestingModule({
      imports: [UsagePage],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(UsagePage);
    fixture.detectChanges();
    const req = http.expectOne('/v1/usage/current');
    if (current === 'error') req.flush({ title: 'Forbidden', status: 403 }, { status: 403, statusText: 'Forbidden' });
    else req.flush(current);
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  const q = (el: HTMLElement, id: string) => el.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const toggle = (el: HTMLElement) => {
    const b = q(el, 'hard-stop')?.querySelector<HTMLButtonElement>('button');
    if (!b) throw new Error('no hard-stop switch');
    return b;
  };

  afterEach(() => {
    http.verify();
    vi.restoreAllMocks();
  });

  it('shows the month against the allowance and the alert state', async () => {
    const el = await setup('viewer');
    expect(q(el, 'usage-month')?.textContent).toContain('This month (2026-12)');
    expect(q(el, 'usage-month')?.textContent).toContain('Plan: starter');
    expect(q(el, 'minutes')?.textContent).toContain('250 / 300 (83%)');
    expect(q(el, 'sessions')?.textContent).toBe('9');
    expect(q(el, 'cost')?.textContent).toContain('1.50 USD');
    expect(el.textContent).toContain('80% alert sent');
    expect(el.textContent).not.toContain('100% alert sent');
    expect(q(el, 'usage-state')?.textContent).toContain("83% of this month's allowance");
  });

  it('hides the export and locks the hard stop for viewers', async () => {
    const el = await setup('viewer');
    expect(q(el, 'export')).toBeNull();
    expect(toggle(el).disabled).toBe(true);
  });

  it('lets admins export but not change the hard stop', async () => {
    const el = await setup('admin');
    expect(q(el, 'export')).not.toBeNull();
    expect(toggle(el).disabled).toBe(true);
  });

  it('lets owners switch the hard stop on', async () => {
    const el = await setup('owner');
    toggle(el).click();
    const req = http.expectOne('/v1/usage/settings');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toEqual({ hard_stop: true });
    req.flush(usage({ hard_stop: true }));
    await fixture.whenStable();
    expect(el.textContent).toContain('Hard stop is on.');
    expect(toggle(el).getAttribute('aria-checked')).toBe('true');
  });

  it('switches the hard stop off', async () => {
    const el = await setup('owner', usage({ hard_stop: true }));
    toggle(el).click();
    http.expectOne('/v1/usage/settings').flush(usage({ hard_stop: false }));
    await fixture.whenStable();
    expect(el.textContent).toContain('Hard stop is off.');
  });

  it('reverts the switch and shows the problem when saving fails', async () => {
    const el = await setup('owner');
    toggle(el).click();
    http
      .expectOne('/v1/usage/settings')
      .flush({ title: 'Forbidden', status: 403 }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('Forbidden');
    expect(toggle(el).getAttribute('aria-checked')).toBe('false');
  });

  it('downloads the CSV of the chosen month', async () => {
    const created = vi.fn(() => 'blob:usage');
    const revoked = vi.fn();
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: created, revokeObjectURL: revoked }));
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    const el = await setup('admin');
    const month = q(el, 'export-month') as HTMLInputElement;
    expect(month.value).toBe('2026-12');
    month.value = '2026-11';
    month.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    q(el, 'export')?.click();
    const req = http.expectOne((r) => r.url === '/v1/usage/export');
    expect(req.request.params.get('month')).toBe('2026-11');
    expect(req.request.responseType).toBe('blob');
    req.flush(new Blob(['month\r\n'], { type: 'text/csv' }));
    await fixture.whenStable();
    expect(created).toHaveBeenCalled();
    expect(click).toHaveBeenCalled();
    expect(revoked).toHaveBeenCalledWith('blob:usage');
  });

  it('disables the download for an invalid month', async () => {
    const el = await setup('admin');
    const month = q(el, 'export-month') as HTMLInputElement;
    month.value = '';
    month.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect((q(el, 'export') as HTMLButtonElement).disabled).toBe(true);
  });

  it('shows the problem when the export fails', async () => {
    const el = await setup('owner');
    q(el, 'export')?.click();
    http
      .expectOne((r) => r.url === '/v1/usage/export')
      .flush(new Blob(['{}']), { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(el.querySelector('[role="alert"]')).not.toBeNull();
    expect((q(el, 'export') as HTMLButtonElement).disabled).toBe(false);
  });

  it('shows the problem when usage cannot be read', async () => {
    const el = await setup('viewer', 'error');
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('Forbidden');
    expect(q(el, 'usage-month')).toBeNull();
  });

  it('shows the 100 percent alert time and no state line below 80 percent', async () => {
    const el = await setup('viewer', usage({ pct: 40, minutes_used: 120, alert_level: 'none', alert_80_sent_at: null, alert_100_sent_at: '2026-12-01T00:00:00Z' }));
    expect(el.textContent).toContain('100% alert sent');
    expect(q(el, 'usage-state')).toBeNull();
  });
});

describe('isMonth', () => {
  it('accepts YYYY-MM only', () => {
    expect(isMonth('2026-12')).toBe(true);
    expect(isMonth('2026-13')).toBe(false);
    expect(isMonth('2026-1')).toBe(false);
    expect(isMonth('')).toBe(false);
  });
});

describe('saveBlob', () => {
  it('clicks a temporary download link', () => {
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:x', revokeObjectURL: () => undefined }));
    let name = '';
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      name = this.download;
    });
    saveBlob(new Blob(['a']), 'usage-2026-12.csv');
    expect(name).toBe('usage-2026-12.csv');
    vi.restoreAllMocks();
  });
});
