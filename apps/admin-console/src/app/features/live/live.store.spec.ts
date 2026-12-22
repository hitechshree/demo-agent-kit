import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { of } from 'rxjs';
import { session } from '../../../testing/fakes';
import { LivePage } from './live.page';
import { LiveStore, RECONNECT_DELAY_MS } from './live.store';

function streamOf(chunks: string[]): ReadableStream<Uint8Array> {
  const encoder = new TextEncoder();
  return new ReadableStream({
    start(controller) {
      for (const c of chunks) controller.enqueue(encoder.encode(c));
      controller.close();
    },
  });
}

describe('Live', () => {
  let http: HttpTestingController;
  let fetchMock: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
    vi.setSystemTime(new Date('2026-12-01T10:01:05Z'));
    fetchMock = vi.fn();
    vi.stubGlobal('fetch', fetchMock);
    TestBed.configureTestingModule({
      imports: [LivePage],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: OidcSecurityService, useValue: { getAccessToken: () => of('tok') } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('loads live sessions, applies SSE updates with the bearer token, and reconnects when the stream ends', async () => {
    const live = session({ status: 'live', started_at: '2026-12-01T10:00:00Z', ended_at: null });
    fetchMock.mockResolvedValue(
      new Response(streamOf(['event: live\ndata: ', `${JSON.stringify([live, { ...live, id: 's2' }])}\n\n`, 'event: other\ndata: 1\n\n']), {
        status: 200,
      }),
    );
    const fixture = TestBed.createComponent(LivePage);
    fixture.detectChanges();
    http.expectOne('/v1/sessions/live').flush([live]);
    await vi.waitFor(() => {
      expect(fixture.debugElement.injector.get(LiveStore).sessions().length).toBe(2);
    });
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe('/v1/sessions/live/stream');
    expect((init.headers as Record<string, string>)['Authorization']).toBe('Bearer tok');
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelectorAll('[data-testid="live"] tr[mat-row]').length).toBe(2);
    expect(el.textContent).toContain('1:05');

    fetchMock.mockResolvedValue(new Response(null, { status: 503 }));
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAY_MS);
    expect(fetchMock).toHaveBeenCalledTimes(2);
    await fixture.whenStable();
    expect(el.textContent).toContain('Live stream failed (503)');
    fixture.destroy();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAY_MS * 2);
    expect(fetchMock.mock.calls.length).toBeLessThanOrEqual(3);
  });

  it('shows an empty state and the initial load error', async () => {
    fetchMock.mockRejectedValue(new Error('offline'));
    const fixture = TestBed.createComponent(LivePage);
    fixture.detectChanges();
    http.expectOne('/v1/sessions/live').flush({ title: 'Unauthorized', status: 401 }, { status: 401, statusText: 'Unauthorized' });
    await vi.advanceTimersByTimeAsync(10);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('No live sessions right now.');
    expect(el.textContent).toContain('offline');
    fixture.destroy();
  });
});
