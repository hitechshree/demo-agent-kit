import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { Problem, problemMessages } from '../core/api/problem';

/** Shows an API problem (title, detail and field errors) inline; renders nothing when there is none. */
@Component({
  selector: 'da-problem-banner',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (messages().length > 0) {
      <div class="problem" role="alert">
        @for (m of messages(); track $index) {
          <div>{{ m }}</div>
        }
      </div>
    }
  `,
  styles: `
    .problem {
      margin: 8px 0;
      padding: 8px 12px;
      border-radius: 4px;
      background: var(--mat-sys-error-container);
      color: var(--mat-sys-on-error-container);
    }
  `,
})
export class ProblemBanner {
  readonly problem = input<Problem | null>(null);
  protected readonly messages = computed(() => {
    const p = this.problem();
    return p ? problemMessages(p) : [];
  });
}
