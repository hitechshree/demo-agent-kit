import { Injectable, computed, inject, signal } from '@angular/core';
import { EMPTY, Observable, expand, reduce } from 'rxjs';
import { SessionDetail, SessionEvent, SessionEventPage } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { qualificationRows, timelineOrigin, toolRows, transcriptLines, turnRows } from './replay';
import { SessionsApi } from './sessions.api';

/** Upper bound on event pages read for one replay (500 events each). */
export const MAX_EVENT_PAGES = 20;

/** Session detail state: the session with brief and links, every event, and the views derived from them. */
@Injectable()
export class SessionDetailStore {
  private readonly api = inject(SessionsApi);

  readonly detail = signal<SessionDetail | null>(null);
  readonly events = signal<SessionEvent[]>([]);
  readonly loading = signal(false);
  readonly error = signal<Problem | null>(null);
  readonly eventsError = signal<Problem | null>(null);
  readonly ending = signal(false);

  private readonly origin = computed(() => {
    const d = this.detail();
    return d ? timelineOrigin(d.session, this.events()) : Number.NaN;
  });
  readonly transcript = computed(() => transcriptLines(this.events(), this.origin()));
  readonly tools = computed(() => toolRows(this.events(), this.origin()));
  readonly turns = computed(() => turnRows(this.events()));
  readonly qualification = computed(() => qualificationRows(this.events(), this.detail()?.brief?.qualification));
  readonly isOpen = computed(() => ['requested', 'assigned', 'live'].includes(this.detail()?.session.status ?? ''));

  load(id: string): void {
    this.loading.set(true);
    this.error.set(null);
    this.eventsError.set(null);
    this.api.get(id).subscribe({
      next: (d) => {
        this.detail.set(d);
        this.loading.set(false);
      },
      error: (e: unknown) => {
        this.error.set(toProblem(e));
        this.loading.set(false);
      },
    });
    this.allEvents(id).subscribe({
      next: (events) => this.events.set(events),
      error: (e: unknown) => this.eventsError.set(toProblem(e)),
    });
  }

  end(): void {
    const d = this.detail();
    if (!d) return;
    this.ending.set(true);
    this.api.end(d.session.id).subscribe({
      next: () => {
        this.ending.set(false);
        this.detail.set({ ...d, session: { ...d.session, status: 'ending' } });
      },
      error: (e: unknown) => {
        this.ending.set(false);
        this.error.set(toProblem(e));
      },
    });
  }

  private allEvents(id: string): Observable<SessionEvent[]> {
    let pages = 0;
    return this.api.events(id, null).pipe(
      expand((page: SessionEventPage) => {
        pages++;
        return page.next_after !== null && pages < MAX_EVENT_PAGES ? this.api.events(id, page.next_after) : EMPTY;
      }),
      reduce((all: SessionEvent[], page: SessionEventPage) => [...all, ...page.items], []),
    );
  }
}
