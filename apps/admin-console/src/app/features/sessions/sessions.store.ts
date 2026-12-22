import { Injectable, inject, signal } from '@angular/core';
import { SessionFilter, SessionSummary } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { SessionsApi } from './sessions.api';

/** Sessions list state: filter, loaded rows and the next cursor (cursor pagination, 03-api.md 4.1). */
@Injectable()
export class SessionsStore {
  private readonly api = inject(SessionsApi);

  readonly items = signal<SessionSummary[]>([]);
  readonly nextCursor = signal<string | null>(null);
  readonly loading = signal(false);
  readonly error = signal<Problem | null>(null);
  readonly filter = signal<SessionFilter>({});

  search(filter: SessionFilter): void {
    this.filter.set(filter);
    this.fetch(null);
  }

  loadMore(): void {
    const cursor = this.nextCursor();
    if (cursor !== null && !this.loading()) this.fetch(cursor);
  }

  private fetch(cursor: string | null): void {
    this.loading.set(true);
    this.error.set(null);
    this.api.list(this.filter(), cursor).subscribe({
      next: (page) => {
        this.items.update((rows) => (cursor === null ? page.items : [...rows, ...page.items]));
        this.nextCursor.set(page.next_cursor);
        this.loading.set(false);
      },
      error: (e: unknown) => {
        this.error.set(toProblem(e));
        this.loading.set(false);
      },
    });
  }
}
