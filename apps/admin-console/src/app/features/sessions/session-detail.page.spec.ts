import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { SessionEvent } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { fakeAuth, session } from '../../../testing/fakes';
import { SessionDetailPage } from './session-detail.page';
import { MAX_EVENT_PAGES } from './session-detail.store';

function event(id: string, seconds: number, type: string, payload: SessionEvent['payload']): SessionEvent {
  return {
    id,
    turn_id: 't_0001',
    ts: new Date(Date.parse('2026-12-01T10:00:00Z') + seconds * 1000).toISOString(),
    type,
    actor: 'agent',
    payload,
    latency_ms: null,
  };
}

describe('SessionDetailPage', () => {
  let http: HttpTestingController;

  function setup(role: 'viewer' | 'admin') {
    TestBed.configureTestingModule({
      imports: [SessionDetailPage],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: AuthService, useValue: fakeAuth(role) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(SessionDetailPage);
    fixture.componentRef.setInput('id', 's1');
    fixture.detectChanges();
    return fixture;
  }

  afterEach(() => http.verify());

  it('renders the transcript, seeks on click and shows empty states for recording and brief', async () => {
    const fixture = setup('viewer');
    http.expectOne('/v1/sessions/s1').flush({
      session: session(),
      brief: null,
      links: { recording: null, transcript: null, action_log: null },
    });
    http.expectOne('/v1/sessions/s1/events?limit=500').flush({
      items: [event('e1', 2, 'utterance.final', { text: 'Hello' }), event('e2', 4, 'tool.call', { tool: 'navigate' })],
      next_after: 'n1',
    });
    http.expectOne('/v1/sessions/s1/events?limit=500&after=n1').flush({
      items: [event('e3', 9, 'utterance.final', { text: 'Reports' })],
      next_after: null,
    });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="no-recording"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="no-brief"]')).not.toBeNull();
    const lines = el.querySelectorAll<HTMLButtonElement>('[data-testid="transcript"] button');
    expect(lines.length).toBe(2);
    lines[1]?.click();
    await fixture.whenStable();
    expect(lines[1]?.getAttribute('aria-current')).toBe('true');
    expect(el.textContent).not.toContain('End session');
  });

  it('plays the recording, follows time updates, shows the brief and ends a live session as admin', async () => {
    const fixture = setup('admin');
    http.expectOne('/v1/sessions/s1').flush({
      session: session({ status: 'live' }),
      brief: { summary: 'Wants reports', lead_score: 'hot', questions: ['Price?', { text: 'SSO?' }], buyer: { name: 'Priya', role: 'CFO' } },
      links: { recording: 'https://store.example/rec.mp4', transcript: null, action_log: null },
    });
    http.expectOne('/v1/sessions/s1/events?limit=500').flush({
      items: [event('e1', 1, 'utterance.final', { text: 'A' }), event('e2', 5, 'utterance.final', { text: 'B' })],
      next_after: null,
    });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="brief"]')?.textContent).toContain('Wants reports');
    expect(el.querySelector('[data-testid="brief"]')?.textContent).toContain('SSO?');
    const video = el.querySelector<HTMLVideoElement>('video');
    if (!video) throw new Error('no video');
    el.querySelectorAll<HTMLButtonElement>('[data-testid="transcript"] button')[1]?.click();
    expect(video.currentTime).toBe(5);
    Object.defineProperty(video, 'currentTime', { value: 2, configurable: true });
    video.dispatchEvent(new Event('timeupdate'));
    await fixture.whenStable();
    const first = el.querySelectorAll('[data-testid="transcript"] button')[0];
    expect(first?.getAttribute('aria-current')).toBe('true');

    const end = [...el.querySelectorAll('button')].find((b) => b.textContent.includes('End session'));
    end?.click();
    const req = http.expectOne('/v1/sessions/s1/end');
    expect(req.request.body).toEqual({ reason: 'admin_ended' });
    req.flush(null, { status: 202, statusText: 'Accepted' });
    await fixture.whenStable();
    expect(el.querySelector('[data-testid="session-status"]')?.textContent).toContain('ending');
  });

  it('shows errors for the session and for events', async () => {
    const fixture = setup('admin');
    http.expectOne('/v1/sessions/s1').flush({ title: 'Session not found', status: 404 }, { status: 404, statusText: 'Not Found' });
    http.expectOne('/v1/sessions/s1/events?limit=500').flush({ title: 'Boom', status: 500 }, { status: 500, statusText: 'Error' });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Session not found');
  });

  it('stops paging events after the page limit', async () => {
    const fixture = setup('viewer');
    http.expectOne('/v1/sessions/s1').flush({ session: session(), brief: null, links: { recording: null, transcript: null, action_log: null } });
    for (let i = 0; i < MAX_EVENT_PAGES; i++) {
      const url = i === 0 ? '/v1/sessions/s1/events?limit=500' : `/v1/sessions/s1/events?limit=500&after=n${i}`;
      http.expectOne(url).flush({ items: [event(`e${i}`, i, 'utterance.final', { text: `l${i}` })], next_after: `n${i + 1}` });
    }
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).querySelectorAll('[data-testid="transcript"] li').length).toBe(MAX_EVENT_PAGES);
  });
});
