import { ChangeDetectionStrategy, Component, OnInit, inject } from '@angular/core';
import { MatTableModule } from '@angular/material/table';
import { RouterLink } from '@angular/router';
import { ProblemBanner } from '../../shared/problem-banner';
import { formatClock } from '../sessions/replay';
import { LiveStore } from './live.store';

/** Live sessions, list only in v0 (Watch and Whisper need LiveKit viewer tokens, later tasks). */
@Component({
  selector: 'da-live-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [LiveStore],
  imports: [MatTableModule, RouterLink, ProblemBanner],
  template: `
    <h1 i18n>Live</h1>
    <p class="status">{{ store.streaming() ? 'Updating live' : 'Reconnecting…' }}</p>
    <da-problem-banner [problem]="store.error()" />
    @if (store.sessions().length === 0) {
      <p class="empty" i18n>No live sessions right now.</p>
    } @else {
      <table mat-table [dataSource]="store.sessions()" data-testid="live">
        <ng-container matColumnDef="visitor">
          <th mat-header-cell *matHeaderCellDef i18n>Visitor / company</th>
          <td mat-cell *matCellDef="let s">
            <a [routerLink]="['/sessions', s.id]">{{ s.visitor?.name ?? 'Anonymous' }}</a>
            {{ s.visitor?.company ? '· ' + s.visitor?.company : '' }}
          </td>
        </ng-container>
        <ng-container matColumnDef="channel">
          <th mat-header-cell *matHeaderCellDef i18n>Channel</th>
          <td mat-cell *matCellDef="let s">{{ s.channel }}</td>
        </ng-container>
        <ng-container matColumnDef="language">
          <th mat-header-cell *matHeaderCellDef i18n>Language</th>
          <td mat-cell *matCellDef="let s">{{ s.language }}</td>
        </ng-container>
        <ng-container matColumnDef="elapsed">
          <th mat-header-cell *matHeaderCellDef i18n>Elapsed</th>
          <td mat-cell *matCellDef="let s">{{ elapsed(s.started_at ?? s.requested_at) }}</td>
        </ng-container>
        <tr mat-header-row *matHeaderRowDef="columns"></tr>
        <tr mat-row *matRowDef="let row; columns: columns"></tr>
      </table>
    }
  `,
  styles: `
    table { width: 100%; }
    .status, .empty { color: var(--mat-sys-on-surface-variant); }
  `,
})
export class LivePage implements OnInit {
  protected readonly store = inject(LiveStore);
  protected readonly columns = ['visitor', 'channel', 'language', 'elapsed'];

  ngOnInit(): void {
    this.store.start();
  }

  protected elapsed(since: string): string {
    return formatClock((this.store.now() - Date.parse(since)) / 1000);
  }
}
