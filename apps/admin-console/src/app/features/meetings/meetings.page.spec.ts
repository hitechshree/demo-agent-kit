import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { MeetingsPage } from './meetings.page';
import { MeetingBot } from './meetings.models';
import { app, bot, buttonWith, persona, settings, typeInto } from './meetings.testing';

describe('MeetingsPage', () => {
  let http: HttpTestingController;

  async function setup(role: Role, bots: MeetingBot[]) {
    TestBed.configureTestingModule({
      imports: [MeetingsPage],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthService, useValue: fakeAuth(role) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(MeetingsPage);
    fixture.detectChanges();
    http.expectOne('/v1/meetings/bots?limit=100').flush({ items: bots });
    http.expectOne('/v1/apps').flush([app()]);
    http.expectOne('/v1/personas').flush([persona()]);
    http.expectOne('/v1/meetings/settings').flush(settings());
    await fixture.whenStable();
    return fixture;
  }

  afterEach(() => http.verify());

  it('lists upcoming and past bots with platform, title, status and persona', async () => {
    const fixture = await setup('viewer', [
      bot({ title: 'Acme demo', source: 'calendar', status: 'scheduled', scheduled_join_at: '2026-12-17T10:00:00Z' }),
      bot({ meeting_bot_id: 'b2', platform: 'teams', status: 'left', leave_reason: 'call_ended', left_at: '2026-12-15T10:00:00Z' }),
    ]);
    const el = fixture.nativeElement as HTMLElement;
    const upcoming = el.querySelector('[data-testid="upcoming"]');
    expect(upcoming?.textContent).toContain('Zoom');
    expect(upcoming?.textContent).toContain('Acme demo');
    expect(upcoming?.textContent).toContain('Calendar');
    expect(upcoming?.textContent).toContain('Scheduled');
    expect(upcoming?.textContent).toContain('Ava');
    const past = el.querySelector('[data-testid="past"]');
    expect(past?.textContent).toContain('Teams');
    expect(past?.textContent).toContain('call_ended');
    // Viewers see no form and no actions.
    expect(el.querySelector('[data-testid="send-bot"]')).toBeNull();
    expect(el.querySelectorAll('[data-testid="upcoming"] button').length).toBe(0);
  });

  it('sends the agent to a meeting with the form', async () => {
    const fixture = await setup('editor', []);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('No upcoming meetings.');
    const submit = buttonWith(el, 'Send agent');
    typeInto(el, 'input[name="meeting_url"]', 'https://evil.test/j/1');
    await fixture.whenStable();
    expect(el.textContent).toContain('Use a Zoom, Microsoft Teams or Google Meet link.');
    expect(submit.disabled).toBe(true);

    typeInto(el, 'input[name="meeting_url"]', 'https://acme.zoom.us/j/123');
    typeInto(el, 'input[name="company"]', 'Acme');
    typeInto(el, 'textarea[name="notes"]', 'Wants reports');
    await fixture.whenStable();
    expect(submit.disabled).toBe(false);
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    const create = http.expectOne('/v1/meetings/bots');
    expect(create.request.method).toBe('POST');
    expect(create.request.body).toEqual({
      meeting_url: 'https://acme.zoom.us/j/123',
      app_id: 'a1',
      persona_id: null,
      join_at: null,
      buyer_context: { company: 'Acme', notes: 'Wants reports' },
      recording: false,
    });
    create.flush({ meeting_bot_id: 'b9', session_id: 's9', status: 'joining' });
    http.expectOne('/v1/meetings/bots?limit=100').flush({ items: [bot({ meeting_bot_id: 'b9', status: 'joining' })] });
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="upcoming"]')?.textContent).toContain('Joining');
  });

  it('shows server problems from the form', async () => {
    const fixture = await setup('editor', []);
    const el = fixture.nativeElement as HTMLElement;
    typeInto(el, 'input[name="meeting_url"]', 'https://meet.google.com/abc-defg-hij');
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/meetings/bots').flush(
      { type: 'https://errors.demoagent.dev/conflict', title: 'Conflict', status: 409, detail: 'Already in that meeting.' },
      { status: 409, statusText: 'Conflict' },
    );
    await fixture.whenStable();
    expect(el.textContent).toContain('Already in that meeting.');
  });

  it('pauses, resumes and leaves a live bot and cancels a scheduled one', async () => {
    const fixture = await setup('editor', [bot(), bot({ meeting_bot_id: 'b2', status: 'scheduled' })]);
    const el = fixture.nativeElement as HTMLElement;
    buttonWith(el, 'Pause').click();
    http.expectOne('/v1/meetings/bots/b1/pause').flush({});
    await fixture.whenStable();
    buttonWith(el, 'Resume').click();
    http.expectOne('/v1/meetings/bots/b1/resume').flush({});
    await fixture.whenStable();
    buttonWith(el, 'Leave').click();
    http.expectOne('/v1/meetings/bots/b1/leave').flush({});
    http.expectOne('/v1/meetings/bots?limit=100').flush({ items: [bot({ status: 'left' }), bot({ meeting_bot_id: 'b2', status: 'scheduled' })] });
    await fixture.whenStable();
    buttonWith(el, 'Cancel').click();
    http.expectOne('/v1/meetings/bots/b2/leave').flush({});
    http.expectOne('/v1/meetings/bots?limit=100').flush({ items: [] });
    await fixture.whenStable();
    expect(el.textContent).toContain('No past meetings.');
  });
});
