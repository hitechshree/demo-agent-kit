import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Problem, toProblem } from '../../core/api/problem';
import { ProblemBanner } from '../../shared/problem-banner';
import { MeetingsApi } from './meetings.api';

/**
 * OAuth redirect target for calendar connections (ADR 0034): posts the code and state to the Meetings API with the
 * signed-in user's token, then returns to Meetings. The code never leaves this page otherwise.
 */
@Component({
  selector: 'da-calendar-callback-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule, ProblemBanner, RouterLink],
  template: `
    <h1 i18n>Connecting calendar</h1>
    @if (problem(); as p) {
      <da-problem-banner [problem]="p" />
      <a mat-button routerLink="/meetings" i18n>Back to Meetings</a>
    } @else {
      <p i18n>Finishing the connection...</p>
    }
  `,
})
export class CalendarCallbackPage implements OnInit {
  private readonly api = inject(MeetingsApi);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  protected readonly problem = signal<Problem | null>(null);

  ngOnInit(): void {
    const query = this.route.snapshot.queryParamMap;
    const code = query.get('code');
    const state = query.get('state');
    if (query.get('error') !== null || code === null || state === null) {
      this.problem.set({
        type: 'about:blank',
        title: 'The calendar was not connected.',
        status: 400,
        detail: query.get('error') === 'access_denied' ? 'Access was declined.' : null,
        errors: null,
      });
      return;
    }
    this.api.connectCalendar(code, state).subscribe({
      next: () => void this.router.navigate(['/meetings'], { replaceUrl: true }),
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }
}
