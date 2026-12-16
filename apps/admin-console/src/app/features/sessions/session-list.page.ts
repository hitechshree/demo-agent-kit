import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSelectModule } from '@angular/material/select';
import { MatTableModule } from '@angular/material/table';
import { RouterLink } from '@angular/router';
import { ProblemBanner } from '../../shared/problem-banner';
import { sessionsToCsv } from './csv';
import { formatClock } from './replay';
import { SessionsStore } from './sessions.store';

@Component({
  selector: 'da-session-list-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [SessionsStore],
  imports: [
    DatePipe,
    FormsModule,
    RouterLink,
    MatButtonModule,
    MatChipsModule,
    MatFormFieldModule,
    MatInputModule,
    MatProgressBarModule,
    MatSelectModule,
    MatTableModule,
    ProblemBanner,
  ],
  template: `
    <h1 i18n>Sessions</h1>
    <form class="filters" (ngSubmit)="apply()">
      <mat-form-field>
        <mat-label i18n>Search visitor or company</mat-label>
        <input matInput name="q" [(ngModel)]="q" />
      </mat-form-field>
      <mat-form-field>
        <mat-label i18n>Channel</mat-label>
        <mat-select name="channel" [(ngModel)]="channel">
          <mat-option value="">Any</mat-option>
          <mat-option value="widget">widget</mat-option>
          <mat-option value="link">link</mat-option>
          <mat-option value="meeting">meeting</mat-option>
        </mat-select>
      </mat-form-field>
      <mat-form-field>
        <mat-label i18n>Lead score</mat-label>
        <mat-select name="lead_score" [(ngModel)]="leadScore">
          <mat-option value="">Any</mat-option>
          <mat-option value="hot">hot</mat-option>
          <mat-option value="warm">warm</mat-option>
          <mat-option value="cold">cold</mat-option>
        </mat-select>
      </mat-form-field>
      <button mat-flat-button type="submit" i18n>Apply</button>
      <button mat-button type="button" (click)="exportCsv()" [disabled]="store.items().length === 0" i18n>
        Export CSV
      </button>
    </form>

    @if (store.loading()) {
      <mat-progress-bar mode="indeterminate" />
    }
    <da-problem-banner [problem]="store.error()" />

    @if (!store.loading() && store.items().length === 0 && !store.error()) {
      <p class="empty" i18n>No sessions match these filters.</p>
    } @else {
      <table mat-table [dataSource]="store.items()" class="sessions">
        <ng-container matColumnDef="started">
          <th mat-header-cell *matHeaderCellDef i18n>Started</th>
          <td mat-cell *matCellDef="let s">
            <a [routerLink]="['/sessions', s.id]">{{ s.started_at ?? s.requested_at | date: 'medium' }}</a>
          </td>
        </ng-container>
        <ng-container matColumnDef="visitor">
          <th mat-header-cell *matHeaderCellDef i18n>Visitor</th>
          <td mat-cell *matCellDef="let s">{{ s.visitor?.name ?? 'Anonymous' }}</td>
        </ng-container>
        <ng-container matColumnDef="company">
          <th mat-header-cell *matHeaderCellDef i18n>Company</th>
          <td mat-cell *matCellDef="let s">{{ s.visitor?.company ?? '' }}</td>
        </ng-container>
        <ng-container matColumnDef="channel">
          <th mat-header-cell *matHeaderCellDef i18n>Channel</th>
          <td mat-cell *matCellDef="let s">{{ s.channel }}</td>
        </ng-container>
        <ng-container matColumnDef="language">
          <th mat-header-cell *matHeaderCellDef i18n>Language</th>
          <td mat-cell *matCellDef="let s">{{ s.language }}</td>
        </ng-container>
        <ng-container matColumnDef="duration">
          <th mat-header-cell *matHeaderCellDef i18n>Duration</th>
          <td mat-cell *matCellDef="let s">{{ clock(s.duration_s) }}</td>
        </ng-container>
        <ng-container matColumnDef="lead_score">
          <th mat-header-cell *matHeaderCellDef i18n>Lead score</th>
          <td mat-cell *matCellDef="let s">
            @if (s.lead_score) {
              <mat-chip [class]="'score-' + s.lead_score">{{ s.lead_score }}</mat-chip>
            }
          </td>
        </ng-container>
        <ng-container matColumnDef="end_reason">
          <th mat-header-cell *matHeaderCellDef i18n>End reason</th>
          <td mat-cell *matCellDef="let s">{{ s.end_reason ?? s.status }}</td>
        </ng-container>
        <tr mat-header-row *matHeaderRowDef="columns"></tr>
        <tr mat-row *matRowDef="let row; columns: columns"></tr>
      </table>
      @if (store.nextCursor()) {
        <button mat-button (click)="store.loadMore()" [disabled]="store.loading()" i18n>Load more</button>
      }
    }
  `,
  styles: `
    .filters { display: flex; gap: 12px; align-items: baseline; flex-wrap: wrap; }
    .sessions { width: 100%; }
    .empty { color: var(--mat-sys-on-surface-variant); }
  `,
})
export class SessionListPage implements OnInit {
  protected readonly store = inject(SessionsStore);
  protected readonly columns = ['started', 'visitor', 'company', 'channel', 'language', 'duration', 'lead_score', 'end_reason'];
  protected readonly q = signal('');
  protected readonly channel = signal('');
  protected readonly leadScore = signal('');
  protected readonly clock = formatClock;
  /** Last generated export, kept for tests and for re-download. */
  readonly lastExport = signal<string | null>(null);

  ngOnInit(): void {
    this.store.search({});
  }

  protected apply(): void {
    this.store.search({ q: this.q(), channel: this.channel(), lead_score: this.leadScore() });
  }

  protected exportCsv(): void {
    const csv = sessionsToCsv(this.store.items());
    this.lastExport.set(csv);
    const url = URL.createObjectURL(new Blob([csv], { type: 'text/csv;charset=utf-8' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = 'sessions.csv';
    link.click();
    URL.revokeObjectURL(url);
  }
}
