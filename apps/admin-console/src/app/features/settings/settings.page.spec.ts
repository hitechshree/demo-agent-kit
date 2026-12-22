import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TenantSettings } from '../../core/api/api.models';
import { SettingsPage, isOrigin, parseOrigins } from './settings.page';

const settings: TenantSettings = {
  name: 'Acme', slug: 'acme', plan: 'starter', region: 'in', monthly_minutes_allowance: 1000, hard_stop_at_allowance: true,
  data_retention_days: 90, recording_enabled: true, meeting_recording_enabled: false,
  allowed_widget_origins: ['https://www.acme.test'], widget_key: 'pk_test_acme', updated_at: '2026-12-01T00:00:00Z',
};

describe('settings helpers', () => {
  it('parses and checks origins', () => {
    expect(parseOrigins(' https://a.test/ \n\nhttps://a.test\r\nhttp://localhost:3000')).toEqual(['https://a.test', 'http://localhost:3000']);
    expect(isOrigin('https://a.test')).toBe(true);
    expect(isOrigin('http://localhost:3000')).toBe(true);
    expect(isOrigin('https://a.test/path')).toBe(false);
    expect(isOrigin('ftp://a.test')).toBe(false);
  });
});

describe('SettingsPage', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('shows the plan and widget key, validates origins and saves', async () => {
    const fixture = TestBed.createComponent(SettingsPage);
    fixture.detectChanges();
    http.expectOne('/v1/settings/tenant').flush(settings);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="widget-key"]')?.textContent).toBe('pk_test_acme');
    expect(el.querySelector('[data-testid="plan"]')?.textContent).toContain('1000, hard stop');

    const origins = el.querySelector<HTMLTextAreaElement>('[data-testid="settings-origins"]');
    if (!origins) throw new Error('origins missing');
    origins.value = 'https://www.acme.test\nhttps://acme.test/pricing';
    origins.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="bad-origin"]')?.textContent).toContain('https://acme.test/pricing');
    expect(el.querySelector<HTMLButtonElement>('[data-testid="settings-save"]')?.disabled).toBe(true);

    origins.value = 'https://www.acme.test\nhttps://acme.test/';
    origins.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    const put = http.expectOne('/v1/settings/tenant');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({
      name: 'Acme', allowed_widget_origins: ['https://www.acme.test', 'https://acme.test'], recording_enabled: true, meeting_recording_enabled: false,
    });
    put.flush({ ...settings, allowed_widget_origins: ['https://www.acme.test', 'https://acme.test'] });
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="notice"]')?.textContent).toBe('Settings saved.');
  });

  it('shows save errors', async () => {
    const fixture = TestBed.createComponent(SettingsPage);
    fixture.detectChanges();
    http.expectOne('/v1/settings/tenant').flush(settings);
    await fixture.whenStable();
    (fixture.nativeElement as HTMLElement).querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/settings/tenant').flush(
      { title: 'Validation failed', status: 400, errors: { allowed_widget_origins: ['bad'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('allowed_widget_origins: bad');
  });
});
