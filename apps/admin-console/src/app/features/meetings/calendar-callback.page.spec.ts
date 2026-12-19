import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { CalendarCallbackPage } from './calendar-callback.page';
import { connection } from './meetings.testing';

describe('CalendarCallbackPage', () => {
  let http: HttpTestingController;

  async function setup(query: Record<string, string>) {
    TestBed.configureTestingModule({
      imports: [CalendarCallbackPage],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query) } } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    const router = TestBed.inject(Router);
    const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(CalendarCallbackPage);
    fixture.detectChanges();
    await fixture.whenStable();
    return { fixture, navigate };
  }

  afterEach(() => http.verify());

  it('posts the code and state and returns to Meetings', async () => {
    const { navigate } = await setup({ code: 'c0de', state: 's7ate' });
    const post = http.expectOne('/v1/meetings/calendar/connections');
    expect(post.request.body).toEqual({ code: 'c0de', state: 's7ate' });
    post.flush(connection());
    expect(navigate).toHaveBeenCalledWith(['/meetings'], { replaceUrl: true });
  });

  it('explains a declined consent without calling the API', async () => {
    const { fixture } = await setup({ error: 'access_denied' });
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Access was declined.');
  });

  it('shows an API problem', async () => {
    const { fixture } = await setup({ code: 'c', state: 'bad' });
    http.expectOne('/v1/meetings/calendar/connections').flush(
      { type: 'https://errors.demoagent.dev/validation_failed', title: 'Invalid', status: 400, detail: 'The link expired.' },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('The link expired.');
  });
});
