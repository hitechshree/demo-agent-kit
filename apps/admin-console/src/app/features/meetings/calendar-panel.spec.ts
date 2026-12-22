import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { CalendarPanel } from './calendar-panel';
import { ExternalNavigation } from './external-navigation';
import { CalendarConnection } from './meetings.models';
import { app, buttonWith, connection } from './meetings.testing';

describe('CalendarPanel', () => {
  let http: HttpTestingController;
  let visited: string[];

  async function setup(role: Role, list: CalendarConnection[]) {
    visited = [];
    TestBed.configureTestingModule({
      imports: [CalendarPanel],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthService, useValue: fakeAuth(role) },
        { provide: ExternalNavigation, useValue: { go: (url: string) => visited.push(url) } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(CalendarPanel);
    fixture.componentRef.setInput('apps', [app()]);
    fixture.componentRef.setInput('available', { google: true, outlook: false });
    fixture.detectChanges();
    http.expectOne('/v1/meetings/calendar/connections').flush(list);
    await fixture.whenStable();
    return fixture;
  }

  afterEach(() => http.verify());

  it('starts the provider consent flow for configured providers only', async () => {
    const fixture = await setup('editor', []);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('No calendars connected.');
    expect(buttonWith(el, 'Connect Outlook').disabled).toBe(true);
    buttonWith(el, 'Connect Google Calendar').click();
    const authorize = http.expectOne('/v1/meetings/calendar/authorize');
    expect(authorize.request.body).toEqual({ provider: 'google' });
    authorize.flush({ authorization_url: 'https://accounts.google.com/o/oauth2/v2/auth?state=x' });
    expect(visited).toEqual(['https://accounts.google.com/o/oauth2/v2/auth?state=x']);
  });

  it('syncs, changes the rule and disconnects after confirmation', async () => {
    const fixture = await setup('editor', [connection({ last_error: 'invalid_grant', status: 'revoked' })]);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('invalid_grant');

    buttonWith(el, 'Sync now').click();
    http.expectOne('/v1/meetings/calendar/connections/c1/sync').flush({ events: 3, scheduled: 1, cancelled: 0, status: 'active' });
    http.expectOne('/v1/meetings/calendar/connections').flush([connection()]);
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="sync-result"]')?.textContent).toContain('3 events, 1 scheduled');

    (fixture.componentInstance as unknown as { update: (c: CalendarConnection, r: string, a: string | null) => void }).update(
      connection(),
      'external_attendees',
      'a1',
    );
    const patch = http.expectOne('/v1/meetings/calendar/connections/c1');
    expect(patch.request.method).toBe('PATCH');
    expect(patch.request.body).toEqual({ auto_join_rule: 'external_attendees', app_id: 'a1' });
    patch.flush(connection({ auto_join_rule: 'external_attendees', app_id: 'a1' }));
    await fixture.whenStable();

    buttonWith(el, 'Disconnect').click();
    await fixture.whenStable();
    buttonWith(el, 'Confirm disconnect').click();
    http.expectOne('/v1/meetings/calendar/connections/c1').flush(null);
    await fixture.whenStable();
    expect(el.textContent).toContain('No calendars connected.');
  });

  it("does not offer changes on other users' calendars to editors", async () => {
    const fixture = await setup('editor', [connection({ mine: false })]);
    const el = fixture.nativeElement as HTMLElement;
    expect([...el.querySelectorAll('button')].some((b) => b.textContent.trim() === 'Sync now')).toBe(false);
  });

  it('shows load failures', async () => {
    visited = [];
    TestBed.configureTestingModule({
      imports: [CalendarPanel],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth('admin') }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(CalendarPanel);
    fixture.detectChanges();
    http.expectOne('/v1/meetings/calendar/connections').flush(
      { type: 'about:blank', title: 'Boom', status: 500, detail: null },
      { status: 500, statusText: 'Error' },
    );
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Boom');
  });
});
