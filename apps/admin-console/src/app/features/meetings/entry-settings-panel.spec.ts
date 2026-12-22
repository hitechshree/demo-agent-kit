import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { EntrySettingsPanel } from './entry-settings-panel';
import { EntrySettings } from './meetings.models';
import { app, settings, typeInto } from './meetings.testing';

describe('EntrySettingsPanel', () => {
  let http: HttpTestingController;

  async function setup(role: Role, value: EntrySettings) {
    TestBed.configureTestingModule({
      imports: [EntrySettingsPanel],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(EntrySettingsPanel);
    fixture.componentRef.setInput('settings', value);
    fixture.componentRef.setInput('apps', [app()]);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  }

  afterEach(() => http.verify());

  it('saves the agent address and Slack link for admins', async () => {
    const fixture = await setup('admin', settings({ slack_team_id: 'T0OLD', slack_timezone: 'Asia/Kolkata' }));
    const saved: EntrySettings[] = [];
    fixture.componentInstance.saved.subscribe((s) => saved.push(s));
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector<HTMLInputElement>('input[name="slack_team_id"]')?.value).toBe('T0OLD');
    expect(el.textContent).toContain('demo@internal.agents.test');

    typeInto(el, 'input[name="agent_address"]', ' sales-demo@acme.test ');
    typeInto(el, 'input[name="slack_team_id"]', 'T0NEW');
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    const put = http.expectOne('/v1/meetings/settings');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({
      agent_address: 'sales-demo@acme.test',
      slack_team_id: 'T0NEW',
      slack_default_app_id: null,
      slack_timezone: 'Asia/Kolkata',
    });
    put.flush(settings({ slack_team_id: 'T0NEW' }));
    await fixture.whenStable();
    expect(saved.length).toBe(1);
  });

  it('shows validation problems', async () => {
    const fixture = await setup('owner', settings());
    const el = fixture.nativeElement as HTMLElement;
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/meetings/settings').flush(
      { type: 'https://errors.demoagent.dev/validation_failed', title: 'Invalid', status: 400, detail: null,
        errors: { slack_timezone: ['slack_timezone must be an IANA time zone'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    expect(el.textContent).toContain('slack_timezone must be an IANA time zone');
  });

  it('is read-only for editors and says when Slack is not configured', async () => {
    const fixture = await setup('editor', settings({ slack_enabled: false }));
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('button[type="submit"]')).toBeNull();
    expect(el.textContent).toContain('Slack commands are not configured on the server.');
  });
});
