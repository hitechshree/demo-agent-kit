import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Persona, TargetApp } from '../../core/api/api.models';
import { SendBotForm } from './send-bot-form';
import { CreateBotResponse } from './meetings.models';
import { app, buttonWith, persona, typeInto } from './meetings.testing';

describe('SendBotForm', () => {
  let http: HttpTestingController;

  async function setup(apps: TargetApp[], personas: Persona[]): Promise<ComponentFixture<SendBotForm>> {
    TestBed.configureTestingModule({
      imports: [SendBotForm],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(SendBotForm);
    fixture.componentRef.setInput('apps', apps);
    fixture.componentRef.setInput('personas', personas);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  }

  /** Opens a mat-select by its form name and picks the option with this text. */
  async function choose(fixture: ComponentFixture<SendBotForm>, name: string, text: string): Promise<void> {
    const el = fixture.nativeElement as HTMLElement;
    const trigger = el.querySelector<HTMLElement>(`mat-select[name="${name}"] .mat-mdc-select-trigger`);
    if (!trigger) throw new Error(`no select ${name}`);
    trigger.click();
    fixture.detectChanges();
    await fixture.whenStable();
    const option = [...document.querySelectorAll<HTMLElement>('mat-option')].find((o) => o.textContent.trim() === text);
    if (!option) throw new Error(`no option ${text}`);
    option.click();
    fixture.detectChanges();
    await fixture.whenStable();
  }

  afterEach(() => http.verify());

  it('needs an app choice when the tenant has several apps, then sends persona, time and recording', async () => {
    const fixture = await setup(
      [app(), app({ id: 'a2', name: 'Second App' })],
      [persona(), persona({ id: 'p2', name: 'Ravi' })],
    );
    const el = fixture.nativeElement as HTMLElement;
    const sent: CreateBotResponse[] = [];
    fixture.componentInstance.sent.subscribe((r) => sent.push(r));
    const submit = buttonWith(el, 'Send agent');

    typeInto(el, 'input[name="meeting_url"]', ' https://teams.microsoft.com/l/meetup-join/abc ');
    typeInto(el, 'input[name="join_at"]', '2026-12-18T09:30');
    await fixture.whenStable();
    expect(submit.disabled).toBe(true);

    await choose(fixture, 'app_id', 'Second App');
    await choose(fixture, 'persona_id', 'Ravi');
    el.querySelector<HTMLButtonElement>('mat-slide-toggle button')?.click();
    await fixture.whenStable();
    expect(submit.disabled).toBe(false);

    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    const create = http.expectOne('/v1/meetings/bots');
    expect(create.request.body).toEqual({
      meeting_url: 'https://teams.microsoft.com/l/meetup-join/abc',
      app_id: 'a2',
      persona_id: 'p2',
      join_at: new Date('2026-12-18T09:30').toISOString(),
      buyer_context: null,
      recording: true,
    });
    await fixture.whenStable();
    expect(submit.disabled).toBe(true);
    create.flush({ meeting_bot_id: 'b9', session_id: 's9', status: 'scheduled' });
    await fixture.whenStable();

    expect(sent).toEqual([{ meeting_bot_id: 'b9', session_id: 's9', status: 'scheduled' }]);
    expect(el.querySelector<HTMLInputElement>('input[name="meeting_url"]')?.value).toBe('');
    expect(submit.disabled).toBe(true);
  }, 15_000); // Material select overlays are slow on a loaded runner; about 1 s alone.

  it('cannot send without any app', async () => {
    const fixture = await setup([], []);
    const el = fixture.nativeElement as HTMLElement;
    typeInto(el, 'input[name="meeting_url"]', 'https://zoom.us/j/1');
    await fixture.whenStable();
    expect(buttonWith(el, 'Send agent').disabled).toBe(true);
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectNone('/v1/meetings/bots');
  });

  it('sends only the buyer company when there are no notes', async () => {
    const fixture = await setup([app()], []);
    const el = fixture.nativeElement as HTMLElement;
    typeInto(el, 'input[name="meeting_url"]', 'https://zoom.us/j/1');
    typeInto(el, 'input[name="company"]', '  Acme  ');
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    const create = http.expectOne('/v1/meetings/bots');
    expect(create.request.body).toEqual(expect.objectContaining({ buyer_context: { company: 'Acme' } }));
    create.flush(
      { type: 'https://errors.demoagent.dev/validation_failed', title: 'Invalid', status: 400, detail: 'Bad link.' },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();
    expect(el.textContent).toContain('Bad link.');
    // The link stays so the user can fix it.
    expect(el.querySelector<HTMLInputElement>('input[name="meeting_url"]')?.value).toBe('https://zoom.us/j/1');
  });
});
