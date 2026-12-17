import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatTableModule } from '@angular/material/table';
import { MatTabsModule } from '@angular/material/tabs';
import { Observable } from 'rxjs';
import { Persona, TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { AppsApi } from '../apps/apps.api';
import { PersonasApi } from '../personas/personas.api';
import { CalendarPanel } from './calendar-panel';
import { EntrySettingsPanel } from './entry-settings-panel';
import { MeetingsApi } from './meetings.api';
import { ACTIVE_STATUSES, EntrySettings, MeetingBot, PLATFORM_LABELS, statusLabel } from './meetings.models';
import { SendBotForm } from './send-bot-form';

const SOURCE_LABELS: Record<string, string> = { api: 'Console/API', slack: 'Slack', calendar: 'Calendar', widget: 'Widget' };

/** Meetings (06-frontend.md 3.2): upcoming and past bots with Leave/Pause, the send form, calendars and settings. */
@Component({
  selector: 'da-meetings-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    CalendarPanel,
    DatePipe,
    EntrySettingsPanel,
    MatButtonModule,
    MatChipsModule,
    MatTableModule,
    MatTabsModule,
    ProblemBanner,
    SendBotForm,
  ],
  template: `
    <h1 i18n>Meetings</h1>
    <mat-tab-group>
      <mat-tab label="Bots">
        @if (auth.can('editor')) {
          <da-send-bot-form [apps]="apps()" [personas]="personas()" (sent)="refresh()" />
        }
        <da-problem-banner [problem]="problem()" />
        <h2 i18n>Upcoming and live</h2>
        @if (upcoming().length === 0 && loaded()) {
          <p class="sub" i18n>No upcoming meetings.</p>
        } @else {
          <table mat-table [dataSource]="upcoming()" data-testid="upcoming">
            <ng-container matColumnDef="meeting">
              <th mat-header-cell *matHeaderCellDef i18n>Meeting</th>
              <td mat-cell *matCellDef="let b">
                <span class="platform" [attr.data-platform]="b.platform">{{ platform(b) }}</span>
                {{ b.title ?? '' }}
                <div class="sub">{{ source(b) }}</div>
              </td>
            </ng-container>
            <ng-container matColumnDef="when">
              <th mat-header-cell *matHeaderCellDef i18n>When</th>
              <td mat-cell *matCellDef="let b">{{ (b.scheduled_join_at ?? b.created_at) | date: 'short' }}</td>
            </ng-container>
            <ng-container matColumnDef="status">
              <th mat-header-cell *matHeaderCellDef i18n>Status</th>
              <td mat-cell *matCellDef="let b"><mat-chip [attr.data-status]="b.status">{{ status(b) }}</mat-chip></td>
            </ng-container>
            <ng-container matColumnDef="persona">
              <th mat-header-cell *matHeaderCellDef i18n>Persona</th>
              <td mat-cell *matCellDef="let b">{{ b.bot_name }}</td>
            </ng-container>
            <ng-container matColumnDef="actions">
              <th mat-header-cell *matHeaderCellDef></th>
              <td mat-cell *matCellDef="let b">
                @if (auth.can('editor')) {
                  @if (b.status === 'in_call') {
                    <button mat-button (click)="command(b, 'pause')" [disabled]="busy()" i18n>Pause</button>
                    <button mat-button (click)="command(b, 'resume')" [disabled]="busy()" i18n>Resume</button>
                  }
                  <button mat-button class="danger" (click)="command(b, 'leave')" [disabled]="busy()">
                    {{ b.status === 'scheduled' ? 'Cancel' : 'Leave' }}
                  </button>
                }
              </td>
            </ng-container>
            <tr mat-header-row *matHeaderRowDef="columns"></tr>
            <tr mat-row *matRowDef="let row; columns: columns"></tr>
          </table>
        }
        <h2 i18n>Past</h2>
        @if (past().length === 0 && loaded()) {
          <p class="sub" i18n>No past meetings.</p>
        } @else {
          <table mat-table [dataSource]="past()" data-testid="past">
            <ng-container matColumnDef="meeting">
              <th mat-header-cell *matHeaderCellDef i18n>Meeting</th>
              <td mat-cell *matCellDef="let b">
                <span class="platform" [attr.data-platform]="b.platform">{{ platform(b) }}</span>
                {{ b.title ?? '' }}
                <div class="sub">{{ source(b) }}</div>
              </td>
            </ng-container>
            <ng-container matColumnDef="when">
              <th mat-header-cell *matHeaderCellDef i18n>When</th>
              <td mat-cell *matCellDef="let b">{{ (b.left_at ?? b.status_changed_at) | date: 'short' }}</td>
            </ng-container>
            <ng-container matColumnDef="status">
              <th mat-header-cell *matHeaderCellDef i18n>Status</th>
              <td mat-cell *matCellDef="let b">
                <mat-chip [attr.data-status]="b.status">{{ status(b) }}</mat-chip>
                @if (b.leave_reason) { <div class="sub">{{ b.leave_reason }}</div> }
              </td>
            </ng-container>
            <ng-container matColumnDef="persona">
              <th mat-header-cell *matHeaderCellDef i18n>Persona</th>
              <td mat-cell *matCellDef="let b">{{ b.bot_name }}</td>
            </ng-container>
            <ng-container matColumnDef="actions">
              <th mat-header-cell *matHeaderCellDef></th>
              <td mat-cell *matCellDef="let b"></td>
            </ng-container>
            <tr mat-header-row *matHeaderRowDef="columns"></tr>
            <tr mat-row *matRowDef="let row; columns: columns"></tr>
          </table>
        }
      </mat-tab>
      <mat-tab label="Calendars">
        <ng-template matTabContent>
          <da-calendar-panel [apps]="apps()" [available]="settings()?.calendar_providers ?? {}" />
        </ng-template>
      </mat-tab>
      <mat-tab label="Settings">
        <ng-template matTabContent>
          <da-entry-settings-panel [settings]="settings()" [apps]="apps()" (saved)="settings.set($event)" />
        </ng-template>
      </mat-tab>
    </mat-tab-group>
  `,
  styles: `
    table { width: 100%; margin-bottom: 16px; }
    .sub { color: var(--mat-sys-on-surface-variant); font-size: 12px; }
    .danger { color: var(--mat-sys-error); }
    .platform { font-weight: 600; margin-right: 6px; }
  `,
})
export class MeetingsPage implements OnInit {
  private readonly api = inject(MeetingsApi);
  private readonly appsApi = inject(AppsApi);
  private readonly personasApi = inject(PersonasApi);
  protected readonly auth = inject(AuthService);

  protected readonly bots = signal<MeetingBot[]>([]);
  protected readonly apps = signal<TargetApp[]>([]);
  protected readonly personas = signal<Persona[]>([]);
  protected readonly settings = signal<EntrySettings | null>(null);
  protected readonly loaded = signal(false);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly upcoming = computed(() => this.bots().filter((b) => ACTIVE_STATUSES.includes(b.status)));
  protected readonly past = computed(() => this.bots().filter((b) => !ACTIVE_STATUSES.includes(b.status)));
  protected readonly columns = ['meeting', 'when', 'status', 'persona', 'actions'];

  ngOnInit(): void {
    this.refresh();
    const fail = (e: unknown) => this.problem.set(toProblem(e));
    this.appsApi.list().subscribe({ next: (a) => this.apps.set(a), error: fail });
    this.personasApi.list().subscribe({ next: (p) => this.personas.set(p), error: fail });
    this.api.settings().subscribe({ next: (s) => this.settings.set(s), error: fail });
  }

  refresh(): void {
    this.api.bots().subscribe({
      next: (list) => {
        this.bots.set(list);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  protected platform(b: MeetingBot): string {
    return PLATFORM_LABELS[b.platform];
  }

  protected status(b: MeetingBot): string {
    return statusLabel(b.status);
  }

  protected source(b: MeetingBot): string {
    return SOURCE_LABELS[b.source] ?? b.source;
  }

  protected command(b: MeetingBot, command: 'leave' | 'pause' | 'resume'): void {
    this.run(this.api.command(b.meeting_bot_id, command), () => {
      if (command === 'leave') this.refresh();
    });
  }

  private run<T>(request: Observable<T>, done: (value: T) => void): void {
    this.busy.set(true);
    this.problem.set(null);
    request.subscribe({
      next: (value) => {
        this.busy.set(false);
        done(value);
      },
      error: (e: unknown) => {
        this.busy.set(false);
        this.problem.set(toProblem(e));
      },
    });
  }
}
