import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { TenantSettings } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { ProblemBanner } from '../../shared/problem-banner';
import { SettingsApi } from './settings.api';

/** Origins typed one per line: trimmed, trailing slash removed, empty lines and duplicates dropped. */
export function parseOrigins(text: string): string[] {
  const list = text.split(/\r?\n/).map((l) => l.trim().replace(/\/+$/, '')).filter((l) => l !== '');
  return [...new Set(list)];
}

/** A bare http(s) origin: scheme, host, optional port, nothing else. */
export function isOrigin(value: string): boolean {
  return /^https?:\/\/[a-z0-9.-]+(:\d{1,5})?$/i.test(value);
}

/**
 * Settings > Tenant and Security subset that has an API (ADR 0033): name, allowed widget origins, recording defaults,
 * the publishable widget key, and the read-only plan, allowance and retention (usage and the hard stop live on the
 * Usage & billing page, ADR 0027). Team, SSO, PII redaction,
 * Webhooks and API keys need endpoints that do not exist yet.
 */
@Component({
  selector: 'da-settings-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FormsModule, MatButtonModule, MatCheckboxModule, MatFormFieldModule, MatInputModule, ProblemBanner],
  template: `
    <h1 i18n>Settings</h1>
    <da-problem-banner [problem]="problem()" />
    @if (settings(); as s) {
      <dl class="facts" data-testid="plan">
        <dt i18n>Plan</dt><dd>{{ s.plan }} ({{ s.region }})</dd>
        <dt i18n>Monthly minutes</dt><dd>{{ s.monthly_minutes_allowance }}{{ s.hard_stop_at_allowance ? ', hard stop' : '' }}</dd>
        <dt i18n>Data retention</dt><dd>{{ s.data_retention_days }} days</dd>
        <dt i18n>Widget key</dt><dd><code data-testid="widget-key">{{ s.widget_key ?? 'not issued' }}</code></dd>
        <dt i18n>Last changed</dt><dd>{{ s.updated_at | date: 'medium' }}</dd>
      </dl>
      <form class="form" (ngSubmit)="save()" data-testid="settings-form">
        <mat-form-field>
          <mat-label i18n>Company name</mat-label>
          <input matInput name="name" [(ngModel)]="name" data-testid="settings-name" />
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Allowed widget origins (one per line)</mat-label>
          <textarea matInput name="origins" rows="4" [(ngModel)]="origins" data-testid="settings-origins"></textarea>
          <mat-hint i18n>Like https://www.example.com: no path.</mat-hint>
        </mat-form-field>
        @for (bad of badOrigins(); track bad) {
          <div class="error" data-testid="bad-origin">Not an origin: {{ bad }}</div>
        }
        <mat-checkbox name="recording" [(ngModel)]="recording" i18n>Record widget and link sessions</mat-checkbox>
        <mat-checkbox name="meetingRecording" [(ngModel)]="meetingRecording" i18n>Record meetings by default</mat-checkbox>
        <div>
          <button mat-flat-button type="submit" [disabled]="busy() || badOrigins().length > 0 || name().trim() === ''" data-testid="settings-save" i18n>Save</button>
        </div>
      </form>
      @if (notice(); as n) { <p class="notice" role="status" data-testid="notice">{{ n }}</p> }
    }
  `,
  styles: `
    .facts { display: grid; grid-template-columns: 180px 1fr; gap: 6px 16px; }
    dt { font-weight: 600; } dd { margin: 0; }
    .form { display: flex; flex-direction: column; gap: 8px; max-width: 560px; margin-top: 16px; }
    .error { color: var(--mat-sys-error); } .notice { color: var(--mat-sys-primary); }
  `,
})
export class SettingsPage implements OnInit {
  private readonly api = inject(SettingsApi);
  protected readonly settings = signal<TenantSettings | null>(null);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly busy = signal(false);
  protected readonly notice = signal<string | null>(null);
  protected readonly name = signal('');
  protected readonly origins = signal('');
  protected readonly recording = signal(true);
  protected readonly meetingRecording = signal(false);
  protected readonly badOrigins = computed(() => parseOrigins(this.origins()).filter((o) => !isOrigin(o)));

  ngOnInit(): void {
    this.api.get().subscribe({ next: (s) => this.accept(s), error: (e: unknown) => this.problem.set(toProblem(e)) });
  }

  protected save(): void {
    this.busy.set(true);
    this.problem.set(null);
    this.notice.set(null);
    this.api
      .update({
        name: this.name().trim(),
        allowed_widget_origins: parseOrigins(this.origins()),
        recording_enabled: this.recording(),
        meeting_recording_enabled: this.meetingRecording(),
      })
      .subscribe({
        next: (s) => {
          this.accept(s);
          this.busy.set(false);
          this.notice.set('Settings saved.');
        },
        error: (e: unknown) => {
          this.problem.set(toProblem(e));
          this.busy.set(false);
        },
      });
  }

  private accept(s: TenantSettings): void {
    this.settings.set(s);
    this.name.set(s.name);
    this.origins.set(s.allowed_widget_origins.join('\n'));
    this.recording.set(s.recording_enabled);
    this.meetingRecording.set(s.meeting_recording_enabled);
  }
}
