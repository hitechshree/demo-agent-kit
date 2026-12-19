import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { AuditEntry, AuditFilter } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { downloadFile } from '../../shared/download';
import { ProblemBanner } from '../../shared/problem-banner';
import { AuditApi } from './audit.api';
import { actorLabel, auditChanges, auditToCsv } from './audit.model';

/** Audit log (06-frontend.md 3.2): who changed what, when, with a before/after diff; filter and CSV export. Admin+. */
@Component({
  selector: 'da-audit-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FormsModule, MatButtonModule, MatFormFieldModule, MatInputModule, ProblemBanner],
  template: `
    <h1 i18n>Audit log</h1>
    <da-problem-banner [problem]="problem()" />
    <form class="row" (ngSubmit)="apply()" data-testid="audit-filter">
      <mat-form-field><mat-label i18n>From</mat-label><input matInput type="date" name="from" [(ngModel)]="from" /></mat-form-field>
      <mat-form-field><mat-label i18n>To</mat-label><input matInput type="date" name="to" [(ngModel)]="to" /></mat-form-field>
      <mat-form-field>
        <mat-label i18n>Action starts with</mat-label>
        <input matInput name="action" [(ngModel)]="action" placeholder="forbidden_rule" data-testid="audit-action" />
      </mat-form-field>
      <mat-form-field><mat-label i18n>Entity type</mat-label><input matInput name="entity_type" [(ngModel)]="entityType" /></mat-form-field>
      <button mat-flat-button type="submit" i18n>Filter</button>
      <button mat-button type="button" (click)="exportCsv()" [disabled]="items().length === 0" data-testid="audit-export" i18n>Export CSV</button>
    </form>
    @if (loaded() && items().length === 0) {
      <p class="empty" i18n>No audit entries match.</p>
    }
    <ol class="entries" data-testid="audit-entries">
      @for (e of items(); track e.id) {
        <li>
          <div class="head">
            <span class="when">{{ e.at | date: 'medium' }}</span>
            <code>{{ e.action }}</code>
            <span>{{ e.entity_type }} {{ e.entity_id }}</span>
            <span class="who">{{ actor(e) }}</span>
          </div>
          @if (changes(e); as list) {
            @if (list.length > 0) {
              <table class="diff">
                <tr><th i18n>Field</th><th i18n>Before</th><th i18n>After</th></tr>
                @for (c of list; track c.field) {
                  <tr><td>{{ c.field }}</td><td class="before">{{ c.before }}</td><td class="after">{{ c.after }}</td></tr>
                }
              </table>
            }
          }
        </li>
      }
    </ol>
    @if (nextCursor()) {
      <button mat-stroked-button type="button" (click)="more()" data-testid="audit-more" i18n>Load more</button>
    }
  `,
  styles: `
    .row { display: flex; gap: 12px; flex-wrap: wrap; align-items: center; }
    .entries { list-style: none; padding: 0; }
    .entries li { border-bottom: 1px solid var(--mat-sys-outline-variant); padding: 8px 0; }
    .head { display: flex; gap: 16px; align-items: baseline; flex-wrap: wrap; }
    .when, .who, .empty { color: var(--mat-sys-on-surface-variant); }
    .diff { margin: 6px 0 0 16px; border-collapse: collapse; font-size: 13px; }
    .diff td, .diff th { padding: 2px 8px; text-align: left; vertical-align: top; max-width: 420px; word-break: break-all; }
    .before { background: var(--mat-sys-error-container); } .after { background: var(--mat-sys-primary-container); }
  `,
})
export class AuditPage implements OnInit {
  private readonly api = inject(AuditApi);
  protected readonly items = signal<AuditEntry[]>([]);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loaded = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly from = signal('');
  protected readonly to = signal('');
  protected readonly action = signal('');
  protected readonly entityType = signal('');
  protected readonly changes = auditChanges;
  protected readonly actor = actorLabel;
  private filter: AuditFilter = {};

  ngOnInit(): void {
    this.fetch(null);
  }

  protected apply(): void {
    this.filter = {
      from: this.from() ? new Date(`${this.from()}T00:00:00Z`).toISOString() : undefined,
      to: this.to() ? new Date(Date.parse(`${this.to()}T00:00:00Z`) + 86_400_000).toISOString() : undefined,
      action: this.action(),
      entity_type: this.entityType(),
    };
    this.items.set([]);
    this.fetch(null);
  }

  protected more(): void {
    this.fetch(this.nextCursor());
  }

  protected exportCsv(): void {
    downloadFile(auditToCsv(this.items()), 'audit-log.csv');
  }

  private fetch(cursor: string | null): void {
    this.problem.set(null);
    this.api.list(this.filter, cursor).subscribe({
      next: (page) => {
        this.items.update((list) => [...list, ...page.items]);
        this.nextCursor.set(page.next_cursor);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }
}
