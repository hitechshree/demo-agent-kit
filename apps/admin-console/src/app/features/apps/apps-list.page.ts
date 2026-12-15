import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { MatChipsModule } from '@angular/material/chips';
import { MatTableModule } from '@angular/material/table';
import { RouterLink } from '@angular/router';
import { TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { ProblemBanner } from '../../shared/problem-banner';
import { AppsApi } from './apps.api';

@Component({
  selector: 'da-apps-list-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatChipsModule, MatTableModule, RouterLink, ProblemBanner],
  template: `
    <h1 i18n>Apps</h1>
    <da-problem-banner [problem]="problem()" />
    @if (loaded() && apps().length === 0) {
      <p class="empty" i18n>No target apps yet.</p>
    } @else {
      <table mat-table [dataSource]="apps()">
        <ng-container matColumnDef="name">
          <th mat-header-cell *matHeaderCellDef i18n>Name</th>
          <td mat-cell *matCellDef="let a"><a [routerLink]="['/apps', a.id]">{{ a.name }}</a></td>
        </ng-container>
        <ng-container matColumnDef="base_url">
          <th mat-header-cell *matHeaderCellDef i18n>Base URL</th>
          <td mat-cell *matCellDef="let a">{{ a.base_url }}</td>
        </ng-container>
        <ng-container matColumnDef="status">
          <th mat-header-cell *matHeaderCellDef i18n>Status</th>
          <td mat-cell *matCellDef="let a"><mat-chip>{{ a.status }}</mat-chip></td>
        </ng-container>
        <tr mat-header-row *matHeaderRowDef="columns"></tr>
        <tr mat-row *matRowDef="let row; columns: columns"></tr>
      </table>
    }
  `,
  styles: `table { width: 100%; } .empty { color: var(--mat-sys-on-surface-variant); }`,
})
export class AppsListPage implements OnInit {
  private readonly api = inject(AppsApi);
  protected readonly apps = signal<TargetApp[]>([]);
  protected readonly loaded = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly columns = ['name', 'base_url', 'status'];

  ngOnInit(): void {
    this.api.list().subscribe({
      next: (apps) => {
        this.apps.set(apps);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }
}
