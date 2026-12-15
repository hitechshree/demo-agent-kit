import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatSelectModule } from '@angular/material/select';
import { MatTableModule } from '@angular/material/table';
import { Observable } from 'rxjs';
import { KnowledgeSource } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { KnowledgeApi } from './knowledge.api';

/** Knowledge sources: list, add URL/sitemap, re-ingest, delete (two-step confirm). Changes need editor+. */
@Component({
  selector: 'da-knowledge-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    DatePipe,
    FormsModule,
    MatButtonModule,
    MatChipsModule,
    MatFormFieldModule,
    MatInputModule,
    MatSelectModule,
    MatTableModule,
    ProblemBanner,
  ],
  template: `
    <h1 i18n>Knowledge</h1>
    <da-problem-banner [problem]="problem()" />
    @if (auth.can('editor')) {
      <form class="add" (ngSubmit)="add()" data-testid="add-source">
        <mat-form-field>
          <mat-label i18n>Type</mat-label>
          <mat-select name="type" [(ngModel)]="type">
            <mat-option value="url">url</mat-option>
            <mat-option value="sitemap">sitemap</mat-option>
          </mat-select>
        </mat-form-field>
        <mat-form-field class="uri">
          <mat-label i18n>URL</mat-label>
          <input matInput name="uri" [(ngModel)]="uri" placeholder="https://docs.example.com/pricing" />
        </mat-form-field>
        <mat-form-field>
          <mat-label i18n>Title (optional)</mat-label>
          <input matInput name="title" [(ngModel)]="title" />
        </mat-form-field>
        <button mat-flat-button type="submit" [disabled]="!uriValid() || busy()" i18n>Add source</button>
      </form>
    }
    @if (loaded() && sources().length === 0) {
      <p class="empty" i18n>No knowledge sources yet.</p>
    } @else {
      <table mat-table [dataSource]="sources()" data-testid="sources">
        <ng-container matColumnDef="type">
          <th mat-header-cell *matHeaderCellDef i18n>Type</th>
          <td mat-cell *matCellDef="let s">{{ s.type }}</td>
        </ng-container>
        <ng-container matColumnDef="source">
          <th mat-header-cell *matHeaderCellDef i18n>URI / title</th>
          <td mat-cell *matCellDef="let s">
            <div>{{ s.title ?? s.uri }}</div>
            @if (s.title) { <div class="sub">{{ s.uri }}</div> }
            @if (s.last_error) { <div class="error">{{ s.last_error }}</div> }
          </td>
        </ng-container>
        <ng-container matColumnDef="status">
          <th mat-header-cell *matHeaderCellDef i18n>Status</th>
          <td mat-cell *matCellDef="let s"><mat-chip>{{ s.status }}</mat-chip></td>
        </ng-container>
        <ng-container matColumnDef="chunks">
          <th mat-header-cell *matHeaderCellDef i18n>Chunks</th>
          <td mat-cell *matCellDef="let s">{{ s.chunk_count }}</td>
        </ng-container>
        <ng-container matColumnDef="ingested">
          <th mat-header-cell *matHeaderCellDef i18n>Last ingested</th>
          <td mat-cell *matCellDef="let s">{{ s.last_ingested_at | date: 'medium' }}</td>
        </ng-container>
        <ng-container matColumnDef="actions">
          <th mat-header-cell *matHeaderCellDef></th>
          <td mat-cell *matCellDef="let s">
            @if (auth.can('editor')) {
              <button mat-button (click)="ingest(s)" [disabled]="busy()" i18n>Re-ingest</button>
              @if (confirmDelete() === s.id) {
                <button mat-button class="danger" (click)="remove(s)" [disabled]="busy()" i18n>Confirm delete</button>
              } @else {
                <button mat-button (click)="confirmDelete.set(s.id)" i18n>Delete</button>
              }
            }
          </td>
        </ng-container>
        <tr mat-header-row *matHeaderRowDef="columns"></tr>
        <tr mat-row *matRowDef="let row; columns: columns"></tr>
      </table>
    }
  `,
  styles: `
    .add { display: flex; gap: 12px; align-items: baseline; flex-wrap: wrap; }
    .uri { flex: 1 1 320px; }
    table { width: 100%; }
    .sub, .empty { color: var(--mat-sys-on-surface-variant); }
    .error, .danger { color: var(--mat-sys-error); }
  `,
})
export class KnowledgePage implements OnInit {
  private readonly api = inject(KnowledgeApi);
  protected readonly auth = inject(AuthService);
  protected readonly sources = signal<KnowledgeSource[]>([]);
  protected readonly loaded = signal(false);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly confirmDelete = signal<string | null>(null);
  protected readonly type = signal('url');
  protected readonly uri = signal('');
  protected readonly title = signal('');
  protected readonly uriValid = computed(() => /^https?:\/\/\S+$/.test(this.uri().trim()));
  protected readonly columns = ['type', 'source', 'status', 'chunks', 'ingested', 'actions'];

  ngOnInit(): void {
    this.api.list().subscribe({
      next: (list) => {
        this.sources.set(list);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  protected add(): void {
    if (!this.uriValid()) return;
    const title = this.title().trim();
    const body = {
      app_id: null,
      type: this.type(),
      uri: this.uri().trim(),
      title: title === '' ? null : title,
      include_globs: null,
      exclude_globs: null,
      max_pages: null,
    };
    this.run(this.api.create(body), (created) => {
      this.sources.update((list) => [...list, created]);
      this.uri.set('');
      this.title.set('');
    });
  }

  protected ingest(source: KnowledgeSource): void {
    this.run(this.api.ingest(source.id), (updated) =>
      this.sources.update((list) => list.map((s) => (s.id === updated.id ? updated : s))),
    );
  }

  protected remove(source: KnowledgeSource): void {
    this.run(this.api.remove(source.id), () => {
      this.sources.update((list) => list.filter((s) => s.id !== source.id));
      this.confirmDelete.set(null);
    });
  }

  private run<T>(request: Observable<T>, done: (value: T) => void): void {
    this.busy.set(true);
    this.problem.set(null);
    request.subscribe({
      next: (value) => {
        done(value);
        this.busy.set(false);
      },
      error: (e: unknown) => {
        this.problem.set(toProblem(e));
        this.busy.set(false);
      },
    });
  }
}
