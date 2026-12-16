import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Persona, PersonaRequest } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { Role } from '../../core/auth/roles';
import { fakeAuth } from '../../../testing/fakes';
import { PersonasPage } from './personas.page';

/** Full-page flow; under coverage on a loaded machine it can exceed the default 5 s (BLOCKERS B-013). */
const SLOW_UI_TEST_MS = 15_000;

const ava: Persona = {
  id: 'p1',
  name: 'Ava',
  display_title: 'Product specialist',
  avatar_ref: null,
  voice: {},
  languages: ['en'],
  default_language: 'en',
  tone: 'formal',
  qualification_fields: [{ key: 'role', question: 'Your role?', required: true, order: 1 }],
  greeting: 'Hi',
  disclosure_text: null,
  booking_link: null,
  max_minutes: 30,
  created_at: '',
};

describe('PersonasPage', () => {
  let http: HttpTestingController;

  async function setup(role: Role, list: Persona[]) {
    TestBed.configureTestingModule({
      imports: [PersonasPage],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth(role) }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(PersonasPage);
    fixture.detectChanges();
    http.expectOne('/v1/personas').flush(list);
    await fixture.whenStable();
    return fixture;
  }

  function input(el: HTMLElement, label: string): HTMLInputElement {
    const field = [...el.querySelectorAll('mat-form-field')].find((f) => f.textContent.includes(label));
    const control = field?.querySelector<HTMLInputElement>('input, textarea');
    if (!control) throw new Error(`no field ${label}`);
    return control;
  }

  function set(control: HTMLInputElement, value: string): void {
    control.value = value;
    control.dispatchEvent(new Event('input'));
  }

  function buttonWith(el: HTMLElement, text: string): HTMLButtonElement {
    const b = [...el.querySelectorAll('button')].find((x) => x.textContent.trim() === text);
    if (!b) throw new Error(`no button ${text}`);
    return b;
  }

  afterEach(() => http.verify());

  it('edits a persona and its qualification questions, then saves with PUT', async () => {
    const fixture = await setup('admin', [ava]);
    const el = fixture.nativeElement as HTMLElement;
    expect(input(el, 'Name').value).toBe('Ava');
    set(input(el, 'Name'), 'Ava 2');
    set(input(el, 'Max minutes'), '45');
    set(input(el, 'Greeting'), 'Hello');
    buttonWith(el, 'Add question').click();
    await fixture.whenStable();
    const keys = [...el.querySelectorAll('.question')].map((q) => q.querySelectorAll('input'));
    const second = keys[1];
    if (!second?.[0] || !second[1]) throw new Error('no second question');
    set(second[0], 'budget');
    set(second[1], 'Budget?');
    const checkbox = el.querySelectorAll<HTMLInputElement>('.question input[type="checkbox"]')[1];
    checkbox?.click();
    await fixture.whenStable();
    buttonWith(el, 'Save').click();
    const req = http.expectOne('/v1/personas/p1');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toMatchObject({ name: 'Ava 2', max_minutes: 45, greeting: 'Hello' });
    expect((req.request.body as PersonaRequest).qualification_fields).toEqual([
      { key: 'role', question: 'Your role?', required: true, order: 1 },
      { key: 'budget', question: 'Budget?', required: true, order: 2 },
    ]);
    req.flush({ ...ava, name: 'Ava 2' });
    await fixture.whenStable();
    expect(el.textContent).toContain('Persona saved.');
    expect(el.textContent).toContain('Ava 2 · Product specialist');

    buttonWith(el, 'Remove').click();
    await fixture.whenStable();
    expect(el.querySelectorAll('.question').length).toBe(0);
  }, SLOW_UI_TEST_MS);

  it('blocks invalid input and creates a new persona with POST', async () => {
    const fixture = await setup('owner', []);
    const el = fixture.nativeElement as HTMLElement;
    expect(buttonWith(el, 'Save').disabled).toBe(true);
    expect(el.textContent).toContain('Name is required');
    set(input(el, 'Name'), 'Raj');
    set(input(el, 'Title'), 'Guide');
    set(input(el, 'Booking link'), 'https://cal.example/raj');
    await fixture.whenStable();
    buttonWith(el, 'Save').click();
    const req = http.expectOne('/v1/personas');
    expect(req.request.method).toBe('POST');
    req.flush({ title: 'Validation failed', status: 400, errors: { tone: ['bad'] } }, { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('tone: bad');
    buttonWith(el, 'Save').click();
    http.expectOne('/v1/personas').flush({ ...ava, id: 'p2', name: 'Raj' });
    await fixture.whenStable();
    expect(el.textContent).toContain('Raj · Product specialist');
  });

  it('hides saving for editors and shows load errors', async () => {
    TestBed.configureTestingModule({
      imports: [PersonasPage],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: fakeAuth('editor') }],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(PersonasPage);
    fixture.detectChanges();
    http.expectOne('/v1/personas').flush({ title: 'Down', status: 500 }, { status: 500, statusText: 'Error' });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('Down');
    expect([...el.querySelectorAll('button')].some((b) => b.textContent.trim() === 'Save')).toBe(false);
  });
});
