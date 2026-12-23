import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { of } from 'rxjs';
import { session } from '../../../testing/fakes';
import { LivePage } from './live.page';
import { AuthService } from '../../core/auth/auth.service';
import { LiveStore, MAX_RECONNECT_DELAY_MS, RECONNECT_DELAY_MS } from './live.store';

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

describe('Live stream auth and backoff', () => {
  let fetchMock: ReturnType<typeof vi.fn>;
  let refresh: ReturnType<typeof vi.fn>;
  let sessionExpired: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
    fetchMock = vi.fn();
    vi.stubGlobal('fetch', fetchMock);
    refresh = vi.fn(() => of(false));
    sessionExpired = vi.fn();
    TestBed.configureTestingModule({
      providers: [
        LiveStore,
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: OidcSecurityService, useValue: { getAccessToken: () => of('tok') } },
        { provide: AuthService, useValue: { refreshSession: refresh, sessionExpired } },
      ],
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('stops reconnecting and ends the session on a 401 when the refresh fails', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }));
    const store = TestBed.inject(LiveStore);
    await store.stream();
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(sessionExpired).toHaveBeenCalledTimes(1);
    expect(store.error()?.title).toBe('Live stream failed (401)');
    await vi.advanceTimersByTimeAsync(MAX_RECONNECT_DELAY_MS * 2);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('reconnects after a 401 when the refresh succeeds', async () => {
    refresh.mockReturnValue(of(true));
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }));
    const store = TestBed.inject(LiveStore);
    await store.stream();
    expect(sessionExpired).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAY_MS);
    expect(fetchMock).toHaveBeenCalledTimes(2);
    store.stop();
  });

  it('stops reconnecting on a 403', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 403 }));
    const store = TestBed.inject(LiveStore);
    await store.stream();
    await vi.advanceTimersByTimeAsync(MAX_RECONNECT_DELAY_MS * 2);
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(refresh).not.toHaveBeenCalled();
  });

  it('backs off exponentially up to a cap on other errors', async () => {
    fetchMock.mockImplementation(() => Promise.resolve(new Response(null, { status: 503 })));
    const store = TestBed.inject(LiveStore);
    await store.stream();
    const expected = [5000, 10000, 20000, 40000, 60000, 60000];
    for (const [i, delay] of expected.entries()) {
      await vi.advanceTimersByTimeAsync(delay - 1);
      expect(fetchMock).toHaveBeenCalledTimes(i + 1);
      await vi.advanceTimersByTimeAsync(1);
      expect(fetchMock).toHaveBeenCalledTimes(i + 2);
    }
    store.stop();
  });
});
