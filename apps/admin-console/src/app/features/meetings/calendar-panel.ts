import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatSelectModule } from '@angular/material/select';
import { MatTableModule } from '@angular/material/table';
import { Observable } from 'rxjs';
import { TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { ExternalNavigation } from './external-navigation';
import { MeetingsApi } from './meetings.api';
import { AutoJoinRule, CalendarConnection, CalendarProvider, RULE_LABELS } from './meetings.models';

/** Calendar connections (read-only event scopes) and their auto-join rule (ADR 0034). */
@Component({
  selector: 'da-calendar-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FormsModule, MatButtonModule, MatChipsModule, MatSelectModule, MatTableModule, ProblemBanner],
  template: `
    <da-problem-banner [problem]="problem()" />
    <p class="sub" i18n>
      Connected calendars are read with read-only event access. The agent joins events that match the rule, using the
      meeting link in the invite.
    </p>
    @if (auth.can('editor')) {
      <div class="connect">
        <button mat-stroked-button (click)="connect('google')" [disabled]="busy() || !available()['google']" i18n>
          Connect Google Calendar
        </button>
        <button mat-stroked-button (click)="connect('outlook')" [disabled]="busy() || !available()['outlook']" i18n>
          Connect Outlook
        </button>
      </div>
    }
    @if (loaded() && connections().length === 0) {
      <p class="sub" i18n>No calendars connected.</p>
    } @else {
      <table mat-table [dataSource]="connections()" data-testid="calendars">
        <ng-container matColumnDef="provider">
          <th mat-header-cell *matHeaderCellDef i18n>Calendar</th>
          <td mat-cell *matCellDef="let c">
            {{ c.provider === 'google' ? 'Google' : 'Outlook' }}
            @if (c.mine) { <span class="sub" i18n>(yours)</span> }
          </td>
        </ng-container>
        <ng-container matColumnDef="rule">
          <th mat-header-cell *matHeaderCellDef i18n>Auto-join</th>
          <td mat-cell *matCellDef="let c">
            <mat-select [value]="c.auto_join_rule" (valueChange)="update(c, $event, c.app_id)" [disabled]="!canChange(c)"
              aria-label="Auto-join rule">
              @for (r of rules; track r) {
                <mat-option [value]="r">{{ ruleLabels[r] }}</mat-option>
              }
            </mat-select>
          </td>
        </ng-container>
        <ng-container matColumnDef="app">
          <th mat-header-cell *matHeaderCellDef i18n>App</th>
          <td mat-cell *matCellDef="let c">
            <mat-select [value]="c.app_id" (valueChange)="update(c, c.auto_join_rule, $event)" [disabled]="!canChange(c)"
              aria-label="App">
              <mat-option [value]="null" i18n>Only app</mat-option>
              @for (a of apps(); track a.id) {
                <mat-option [value]="a.id">{{ a.name }}</mat-option>
              }
            </mat-select>
          </td>
        </ng-container>
        <ng-container matColumnDef="status">
          <th mat-header-cell *matHeaderCellDef i18n>Status</th>
          <td mat-cell *matCellDef="let c">
            <mat-chip>{{ c.status }}</mat-chip>
            @if (c.last_error) { <div class="error">{{ c.last_error }}</div> }
            <div class="sub">{{ c.last_synced_at | date: 'short' }}</div>
          </td>
        </ng-container>
        <ng-container matColumnDef="actions">
          <th mat-header-cell *matHeaderCellDef></th>
          <td mat-cell *matCellDef="let c">
            @if (canChange(c)) {
              <button mat-button (click)="sync(c)" [disabled]="busy()" i18n>Sync now</button>
              @if (confirmRemove() === c.id) {
                <button mat-button class="error" (click)="remove(c)" [disabled]="busy()" i18n>Confirm disconnect</button>
              } @else {
                <button mat-button (click)="confirmRemove.set(c.id)" i18n>Disconnect</button>
              }
            }
          </td>
        </ng-container>
        <tr mat-header-row *matHeaderRowDef="columns"></tr>
        <tr mat-row *matRowDef="let row; columns: columns"></tr>
      </table>
    }
    @if (synced(); as s) {
      <p class="sub" data-testid="sync-result">{{ s }}</p>
    }
  `,
  styles: `
    .connect { display: flex; gap: 12px; margin: 8px 0 16px; }
    table { width: 100%; }
    .sub { color: var(--mat-sys-on-surface-variant); }
    .error { color: var(--mat-sys-error); }
  `,
})
export class CalendarPanel implements OnInit {
  private readonly api = inject(MeetingsApi);
  private readonly nav = inject(ExternalNavigation);
  protected readonly auth = inject(AuthService);
  readonly apps = input<TargetApp[]>([]);
  readonly available = input<Record<string, boolean>>({});

  protected readonly connections = signal<CalendarConnection[]>([]);
  protected readonly loaded = signal(false);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly confirmRemove = signal<string | null>(null);
  protected readonly synced = signal<string | null>(null);
  protected readonly rules = Object.keys(RULE_LABELS) as AutoJoinRule[];
  protected readonly ruleLabels = RULE_LABELS;
  protected readonly columns = ['provider', 'rule', 'app', 'status', 'actions'];

  ngOnInit(): void {
    this.api.calendars().subscribe({
      next: (list) => {
        this.connections.set(list);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  /** Owners change their own connection; admins may change any. */
  protected canChange(c: CalendarConnection): boolean {
    return this.auth.can('editor') && (c.mine || this.auth.can('admin'));
  }

  protected connect(provider: CalendarProvider): void {
    this.run(this.api.authorizeCalendar(provider), (url) => this.nav.go(url));
  }

  protected update(c: CalendarConnection, rule: AutoJoinRule, appId: string | null): void {
    this.run(this.api.updateCalendar(c.id, { auto_join_rule: rule, app_id: appId }), (updated) => this.replace(updated));
  }

  protected sync(c: CalendarConnection): void {
    this.run(this.api.syncCalendar(c.id), (r) => {
      this.synced.set(`${r.events} events, ${r.scheduled} scheduled, ${r.cancelled} cancelled (${r.status})`);
      this.api.calendars().subscribe({ next: (list) => this.connections.set(list) });
    });
  }

  protected remove(c: CalendarConnection): void {
    this.run(this.api.removeCalendar(c.id), () => {
      this.connections.update((list) => list.filter((x) => x.id !== c.id));
      this.confirmRemove.set(null);
    });
  }

  private replace(updated: CalendarConnection): void {
    this.connections.update((list) => list.map((x) => (x.id === updated.id ? updated : x)));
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
