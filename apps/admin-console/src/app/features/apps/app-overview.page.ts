import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, input, signal } from '@angular/core';
import { MatChipsModule } from '@angular/material/chips';
import { MatTableModule } from '@angular/material/table';
import { RouterLink } from '@angular/router';
import { forkJoin } from 'rxjs';
import { MapSummary, TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { ProblemBanner } from '../../shared/problem-banner';
import { AppsApi } from './apps.api';

/** Apps > Overview (read-only in v0) with the product map versions; each version opens the JSON editor. */
@Component({
  selector: 'da-app-overview-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, MatChipsModule, MatTableModule, RouterLink, ProblemBanner],
  template: `
    <a routerLink="/apps" i18n>&larr; Apps</a>
    <da-problem-banner [problem]="problem()" />
    @if (app(); as a) {
      <h1>{{ a.name }} <mat-chip>{{ a.status }}</mat-chip></h1>
      <dl class="facts">
        <dt i18n>Base URL</dt><dd>{{ a.base_url }}</dd>
        <dt i18n>URL allowlist</dt>
        <dd><mat-chip-set>@for (glob of a.url_allowlist; track glob) { <mat-chip>{{ glob }}</mat-chip> }</mat-chip-set></dd>
        <dt i18n>Login method</dt><dd>{{ a.login_method }} {{ a.has_credentials ? '(credentials stored)' : '(no credentials)' }}</dd>
        <dt i18n>Zoom</dt><dd>{{ a.zoom_percent }}%</dd>
        <dt i18n>Viewport</dt><dd>{{ a.viewport_width }} x {{ a.viewport_height }}</dd>
      </dl>
      <h2 i18n>Product map versions</h2>
      @if (maps().length === 0) {
        <p class="empty" i18n>No product map yet. Import one or run the explorer.</p>
      } @else {
        <table mat-table [dataSource]="maps()" data-testid="map-versions">
          <ng-container matColumnDef="version">
            <th mat-header-cell *matHeaderCellDef i18n>Version</th>
            <td mat-cell *matCellDef="let m">
              <a [routerLink]="['/apps', a.id, 'maps', m.version]">v{{ m.version }}</a>
              <a class="visual" [routerLink]="['/apps', a.id, 'maps', m.version, 'visual']" [attr.aria-label]="'Visual editor v' + m.version" i18n>visual</a>
            </td>
          </ng-container>
          <ng-container matColumnDef="status">
            <th mat-header-cell *matHeaderCellDef i18n>Status</th>
            <td mat-cell *matCellDef="let m"><mat-chip>{{ m.status }}</mat-chip></td>
          </ng-container>
          <ng-container matColumnDef="source">
            <th mat-header-cell *matHeaderCellDef i18n>Source</th>
            <td mat-cell *matCellDef="let m">{{ m.source }}</td>
          </ng-container>
          <ng-container matColumnDef="created">
            <th mat-header-cell *matHeaderCellDef i18n>Created</th>
            <td mat-cell *matCellDef="let m">{{ m.created_at | date: 'medium' }}</td>
          </ng-container>
          <ng-container matColumnDef="published">
            <th mat-header-cell *matHeaderCellDef i18n>Published</th>
            <td mat-cell *matCellDef="let m">{{ m.published_at | date: 'medium' }}</td>
          </ng-container>
          <tr mat-header-row *matHeaderRowDef="columns"></tr>
          <tr mat-row *matRowDef="let row; columns: columns"></tr>
        </table>
      }
    }
  `,
  styles: `
    .facts { display: grid; grid-template-columns: 160px 1fr; gap: 6px 16px; }
    dt { font-weight: 600; } dd { margin: 0; }
    table { width: 100%; } .visual { margin-left: 12px; } .empty { color: var(--mat-sys-on-surface-variant); }
  `,
})
export class AppOverviewPage implements OnInit {
  readonly appId = input.required<string>();
  private readonly api = inject(AppsApi);
  protected readonly app = signal<TargetApp | null>(null);
  protected readonly maps = signal<MapSummary[]>([]);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly columns = ['version', 'status', 'source', 'created', 'published'];

  ngOnInit(): void {
    forkJoin({ app: this.api.get(this.appId()), maps: this.api.maps(this.appId()) }).subscribe({
      next: ({ app, maps }) => {
        this.app.set(app);
        this.maps.set(maps);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }
}
