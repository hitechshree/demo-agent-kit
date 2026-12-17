import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatSelectModule } from '@angular/material/select';
import { MatSlideToggleModule } from '@angular/material/slide-toggle';
import { Persona, TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { ProblemBanner } from '../../shared/problem-banner';
import { MeetingsApi } from './meetings.api';
import { CreateBotResponse, detectPlatform, localToIso } from './meetings.models';

/** "Send agent to meeting" (06-frontend.md 3.2): URL, time, app, persona, buyer context, recording. */
@Component({
  selector: 'da-send-bot-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, MatButtonModule, MatFormFieldModule, MatInputModule, MatSelectModule, MatSlideToggleModule, ProblemBanner],
  template: `
    <form class="send" (ngSubmit)="send()" data-testid="send-bot">
      <h2 i18n>Send agent to meeting</h2>
      <da-problem-banner [problem]="problem()" />
      <div class="row">
        <mat-form-field class="url">
          <mat-label i18n>Meeting link (Zoom, Teams or Meet)</mat-label>
          <input matInput name="meeting_url" [(ngModel)]="url" autocomplete="off" />
          @if (url() !== '' && !platform()) {
            <mat-hint class="error" i18n>Use a Zoom, Microsoft Teams or Google Meet link.</mat-hint>
          }
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Join at (empty = now)</mat-label>
          <input matInput type="datetime-local" name="join_at" [(ngModel)]="joinAt" />
        </mat-form-field>
      </div>
      <div class="row">
        <mat-form-field>
          <mat-label i18n>App</mat-label>
          <mat-select name="app_id" [(ngModel)]="appId">
            @for (a of apps(); track a.id) {
              <mat-option [value]="a.id">{{ a.name }}</mat-option>
            }
          </mat-select>
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Persona</mat-label>
          <mat-select name="persona_id" [(ngModel)]="personaId">
            <mat-option [value]="null" i18n>Default</mat-option>
            @for (p of personas(); track p.id) {
              <mat-option [value]="p.id">{{ p.name }}</mat-option>
            }
          </mat-select>
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Buyer company</mat-label>
          <input matInput name="company" [(ngModel)]="company" maxlength="200" />
        </mat-form-field>
      </div>
      <mat-form-field class="notes">
        <mat-label i18n>Buyer context (notes for the agent)</mat-label>
        <textarea matInput name="notes" rows="2" [(ngModel)]="notes" maxlength="2000"></textarea>
      </mat-form-field>
      <div class="row">
        <mat-slide-toggle name="recording" [(ngModel)]="recording" i18n>Recording allowed</mat-slide-toggle>
        <button mat-flat-button type="submit" [disabled]="!valid() || busy()" i18n>Send agent</button>
      </div>
    </form>
  `,
  styles: `
    .send { display: flex; flex-direction: column; gap: 4px; max-width: 960px; }
    .row { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
    .url { flex: 1 1 420px; }
    .notes { width: 100%; }
    .error { color: var(--mat-sys-error); }
  `,
})
export class SendBotForm {
  private readonly api = inject(MeetingsApi);
  readonly apps = input<TargetApp[]>([]);
  readonly personas = input<Persona[]>([]);
  readonly sent = output<CreateBotResponse>();

  protected readonly url = signal('');
  protected readonly joinAt = signal('');
  protected readonly appId = signal<string | null>(null);
  protected readonly personaId = signal<string | null>(null);
  protected readonly company = signal('');
  protected readonly notes = signal('');
  protected readonly recording = signal(false);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly platform = computed(() => detectPlatform(this.url()));
  protected readonly chosenApp = computed(() => this.appId() ?? (this.apps().length === 1 ? (this.apps()[0]?.id ?? null) : null));
  protected readonly valid = computed(() => this.platform() !== null && this.chosenApp() !== null);

  protected send(): void {
    const appId = this.chosenApp();
    if (!this.valid() || appId === null) return;
    const company = this.company().trim();
    const notes = this.notes().trim();
    const context = company === '' && notes === '' ? null : { ...(company ? { company } : {}), ...(notes ? { notes } : {}) };
    this.busy.set(true);
    this.problem.set(null);
    this.api
      .createBot({
        meeting_url: this.url().trim(),
        app_id: appId,
        persona_id: this.personaId(),
        join_at: localToIso(this.joinAt()),
        buyer_context: context,
        recording: this.recording(),
      })
      .subscribe({
        next: (created) => {
          this.busy.set(false);
          this.url.set('');
          this.joinAt.set('');
          this.notes.set('');
          this.sent.emit(created);
        },
        error: (e: unknown) => {
          this.busy.set(false);
          this.problem.set(toProblem(e));
        },
      });
  }
}
