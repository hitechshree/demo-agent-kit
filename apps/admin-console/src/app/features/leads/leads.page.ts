import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatSelectModule } from '@angular/material/select';
import { MatTableModule } from '@angular/material/table';
import { RouterLink } from '@angular/router';
import { Lead } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { ProblemBanner } from '../../shared/problem-banner';
import { LeadsApi } from './leads.api';

/**
 * Leads (06-frontend.md 3.2): visitors with their latest brief: score, role, company, next step, sessions count.
 * "Open brief" opens the latest session. The live signal feed and "push to CRM" need APIs that do not exist (ADR 0033).
 */
@Component({
  selector: 'da-leads-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FormsModule, MatButtonModule, MatChipsModule, MatFormFieldModule, MatInputModule, MatSelectModule, MatTableModule, ProblemBanner, RouterLink],
  template: `
    <h1 i18n>Leads</h1>
    <da-problem-banner [problem]="problem()" />
    <form class="row" (ngSubmit)="search()" data-testid="lead-filter">
      <mat-form-field>
        <mat-label i18n>Search name, email, company</mat-label>
        <input matInput name="q" [(ngModel)]="q" data-testid="lead-q" />
      </mat-form-field>
      <mat-form-field>
        <mat-label i18n>Lead score</mat-label>
        <mat-select name="score" [(ngModel)]="score" data-testid="lead-score">
          <mat-option value="" i18n>Any</mat-option>
          <mat-option value="hot">hot</mat-option>
          <mat-option value="warm">warm</mat-option>
          <mat-option value="cold">cold</mat-option>
        </mat-select>
      </mat-form-field>
      <button mat-flat-button type="submit" i18n>Search</button>
    </form>
    @if (loaded() && leads().length === 0) {
      <p class="empty" i18n>No leads match.</p>
    } @else {
      <table mat-table [dataSource]="leads()" data-testid="leads">
        <ng-container matColumnDef="visitor">
          <th mat-header-cell *matHeaderCellDef i18n>Visitor</th>
          <td mat-cell *matCellDef="let l"><div>{{ l.name ?? l.email ?? 'Anonymous' }}</div><div class="sub">{{ l.email }}</div></td>
        </ng-container>
        <ng-container matColumnDef="company">
          <th mat-header-cell *matHeaderCellDef i18n>Company / role</th>
          <td mat-cell *matCellDef="let l">{{ l.company }}<div class="sub">{{ l.role }}</div></td>
        </ng-container>
        <ng-container matColumnDef="score">
          <th mat-header-cell *matHeaderCellDef i18n>Score</th>
          <td mat-cell *matCellDef="let l">
            @if (l.lead_score) { <mat-chip [class]="'score-' + l.lead_score">{{ l.lead_score }}</mat-chip> }
          </td>
        </ng-container>
        <ng-container matColumnDef="next">
          <th mat-header-cell *matHeaderCellDef i18n>Next step</th>
          <td mat-cell *matCellDef="let l">{{ l.next_step }}</td>
        </ng-container>
        <ng-container matColumnDef="sessions">
          <th mat-header-cell *matHeaderCellDef i18n>Sessions</th>
          <td mat-cell *matCellDef="let l">{{ l.sessions_count }}</td>
        </ng-container>
        <ng-container matColumnDef="seen">
          <th mat-header-cell *matHeaderCellDef i18n>Last seen</th>
          <td mat-cell *matCellDef="let l">{{ l.last_seen_at | date: 'medium' }}</td>
        </ng-container>
        <ng-container matColumnDef="open">
          <th mat-header-cell *matHeaderCellDef></th>
          <td mat-cell *matCellDef="let l">
            @if (l.latest_session_id) { <a [routerLink]="['/sessions', l.latest_session_id]" i18n>Open brief</a> }
          </td>
        </ng-container>
        <tr mat-header-row *matHeaderRowDef="columns"></tr>
        <tr mat-row *matRowDef="let row; columns: columns"></tr>
      </table>
    }
  `,
  styles: `
    .row { display: flex; gap: 12px; flex-wrap: wrap; align-items: center; }
    table { width: 100%; } .sub, .empty { color: var(--mat-sys-on-surface-variant); font-size: 12px; }
    .score-hot { background: var(--mat-sys-error-container); } .score-warm { background: var(--mat-sys-tertiary-container); }
  `,
})
export class LeadsPage implements OnInit {
  private readonly api = inject(LeadsApi);
  protected readonly leads = signal<Lead[]>([]);
  protected readonly loaded = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly q = signal('');
  protected readonly score = signal('');
  protected readonly columns = ['visitor', 'company', 'score', 'next', 'sessions', 'seen', 'open'];

  ngOnInit(): void {
    this.search();
  }

  protected search(): void {
    this.problem.set(null);
    this.api.list({ q: this.q(), score: this.score() }).subscribe({
      next: (leads) => {
        this.leads.set(leads);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }
}
