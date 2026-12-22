import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { UsageBanner, usageMessage } from './usage-banner';
import { UsageCurrent } from './usage.api';

function usage(overrides: Partial<UsageCurrent> = {}): UsageCurrent {
  return {
    month: '2026-12',
    plan: 'starter',
    minutes_used: 120,
    allowance: 300,
    pct: 40,
    alert_level: 'none',
    hard_stop: false,
    blocked: false,
    sessions: 9,
    cost_usd: 1.5,
    ...overrides,
  };
}

describe('UsageBanner', () => {
  let http: HttpTestingController;

  async function render(response: UsageCurrent | 'error') {
    TestBed.configureTestingModule({ imports: [UsageBanner], providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(UsageBanner);
    fixture.detectChanges();
    const req = http.expectOne('/v1/usage/current');
    if (response === 'error') {
      req.flush({ title: 'Boom' }, { status: 500, statusText: 'Server Error' });
    } else {
      req.flush(response);
    }
    await fixture.whenStable();
    return (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>('[data-testid="usage-banner"]');
  }

  afterEach(() => http.verify());

  it('shows nothing below 80 percent', async () => {
    expect(await render(usage())).toBeNull();
  });

  it('warns from 80 percent', async () => {
    const banner = await render(usage({ minutes_used: 250, pct: 83, alert_level: 'warning' }));
    expect(banner?.getAttribute('role')).toBe('status');
    expect(banner?.classList.contains('reached')).toBe(false);
    expect(banner?.textContent).toContain("You have used 83% of this month's allowance (250 of 300 demo minutes).");
  });

  it('says new demos are blocked at 100 percent with the hard stop on', async () => {
    const banner = await render(usage({ minutes_used: 300, pct: 100, alert_level: 'reached', hard_stop: true, blocked: true }));
    expect(banner?.getAttribute('role')).toBe('alert');
    expect(banner?.classList.contains('reached')).toBe(true);
    expect(banner?.textContent).toContain('New demos are blocked');
  });

  it('hides itself when usage cannot be read', async () => {
    expect(await render('error')).toBeNull();
  });
});

describe('usageMessage', () => {
  it('says demos keep running at 100 percent without the hard stop', () => {
    const m = usageMessage(usage({ minutes_used: 312.4, pct: 104, alert_level: 'reached' }));
    expect(m?.reached).toBe(true);
    expect(m?.text).toContain('(312 of 300 demo minutes)');
    expect(m?.text).toContain('Demos keep running');
  });

  it('returns null without a reading', () => {
    expect(usageMessage(null)).toBeNull();
  });
});
