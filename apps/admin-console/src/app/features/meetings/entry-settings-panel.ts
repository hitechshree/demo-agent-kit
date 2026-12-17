import { ChangeDetectionStrategy, Component, effect, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatSelectModule } from '@angular/material/select';
import { TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { MeetingsApi } from './meetings.api';
import { EntrySettings } from './meetings.models';

function blankToNull(value: string): string | null {
  const t = value.trim();
  return t === '' ? null : t;
}

/** Agent address for calendar invites and the Slack workspace link (ADR 0034). Changes need admin. */
@Component({
  selector: 'da-entry-settings-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, MatButtonModule, MatFormFieldModule, MatInputModule, MatSelectModule, ProblemBanner],
  template: `
    <da-problem-banner [problem]="problem()" />
    <form class="settings" (ngSubmit)="save()" data-testid="entry-settings">
      <h3 i18n>Agent address</h3>
      <p class="sub" i18n>Invite this address to a calendar event and a connected calendar sends the agent.</p>
      <mat-form-field class="wide">
        <mat-label i18n>Agent address</mat-label>
        <input matInput name="agent_address" [(ngModel)]="address" [placeholder]="settings()?.agent_address_default ?? ''"
          [disabled]="!admin()" />
        <mat-hint i18n>Leave empty to use {{ settings()?.agent_address_default ?? 'the default' }}</mat-hint>
      </mat-form-field>

      <h3 i18n>Slack</h3>
      <p class="sub">
        <span i18n>Members of the linked workspace can type</span>
        <code>/demo-agent join &lt;link&gt; [at HH:MM] [app &lt;name&gt;]</code>.
        @if (!settings()?.slack_enabled) {
          <span class="error" i18n>Slack commands are not configured on the server.</span>
        }
      </p>
      <div class="row">
        <mat-form-field>
          <mat-label i18n>Slack team id</mat-label>
          <input matInput name="slack_team_id" [(ngModel)]="teamId" placeholder="T0123ABCD" [disabled]="!admin()" />
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Time zone for "at HH:MM"</mat-label>
          <input matInput name="slack_timezone" [(ngModel)]="timezone" placeholder="Europe/Berlin" [disabled]="!admin()" />
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Default app</mat-label>
          <mat-select name="slack_default_app_id" [(ngModel)]="defaultApp" [disabled]="!admin()">
            <mat-option [value]="null" i18n>None</mat-option>
            @for (a of apps(); track a.id) {
              <mat-option [value]="a.id">{{ a.name }}</mat-option>
            }
          </mat-select>
        </mat-form-field>
      </div>
      @if (admin()) {
        <button mat-flat-button type="submit" [disabled]="busy()" i18n>Save settings</button>
      }
    </form>
  `,
  styles: `
    .settings { max-width: 860px; }
    .row { display: flex; gap: 12px; flex-wrap: wrap; }
    .wide { width: 100%; max-width: 480px; }
    .sub { color: var(--mat-sys-on-surface-variant); }
    .error { color: var(--mat-sys-error); }
  `,
})
export class EntrySettingsPanel {
  private readonly api = inject(MeetingsApi);
  private readonly auth = inject(AuthService);
  readonly settings = input<EntrySettings | null>(null);
  readonly apps = input<TargetApp[]>([]);
  readonly saved = output<EntrySettings>();

  protected readonly admin = () => this.auth.can('admin');
  protected readonly address = signal('');
  protected readonly teamId = signal('');
  protected readonly timezone = signal('UTC');
  protected readonly defaultApp = signal<string | null>(null);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Problem | null>(null);

  constructor() {
    effect(() => {
      const s = this.settings();
      if (!s) return;
      this.address.set(s.agent_address_custom ?? '');
      this.teamId.set(s.slack_team_id ?? '');
      this.timezone.set(s.slack_timezone);
      this.defaultApp.set(s.slack_default_app_id);
    });
  }

  protected save(): void {
    this.busy.set(true);
    this.problem.set(null);
    this.api
      .saveSettings({
        agent_address: blankToNull(this.address()),
        slack_team_id: blankToNull(this.teamId()),
        slack_default_app_id: this.defaultApp(),
        slack_timezone: blankToNull(this.timezone()),
      })
      .subscribe({
        next: (s) => {
          this.busy.set(false);
          this.saved.emit(s);
        },
        error: (e: unknown) => {
          this.busy.set(false);
          this.problem.set(toProblem(e));
        },
      });
  }
}
