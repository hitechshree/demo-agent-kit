import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { UsageApi, UsageCurrent } from './usage.api';

/**
 * Console banner for the monthly minutes allowance (ADR 0027): a warning from 80 %, an error at 100 % saying whether
 * new demos are blocked (hard stop). Renders nothing below 80 % or when usage cannot be read: the banner is advisory
 * and must never block the console.
 */
@Component({
  selector: 'da-usage-banner',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (message(); as m) {
      <div class="usage" [class.reached]="m.reached" [attr.role]="m.reached ? 'alert' : 'status'" data-testid="usage-banner">
        {{ m.text }}
      </div>
    }
  `,
  styles: `
    .usage {
      margin: 0 0 12px;
      padding: 8px 12px;
      border-radius: 4px;
      background: var(--mat-sys-tertiary-container);
      color: var(--mat-sys-on-tertiary-container);
    }
    .usage.reached {
      background: var(--mat-sys-error-container);
      color: var(--mat-sys-on-error-container);
    }
  `,
})
export class UsageBanner implements OnInit {
  private readonly api = inject(UsageApi);
  protected readonly usage = signal<UsageCurrent | null>(null);

  protected readonly message = computed(() => usageMessage(this.usage()));

  ngOnInit(): void {
    this.api.current().subscribe({
      next: (u) => this.usage.set(u),
      error: () => this.usage.set(null),
    });
  }
}

/** The banner text for a usage reading; null when no banner is due. */
export function usageMessage(u: UsageCurrent | null): { text: string; reached: boolean } | null {
  if (!u || u.alert_level === 'none') return null;
  const minutes = `${Math.round(u.minutes_used)} of ${u.allowance} demo minutes`;
  if (u.alert_level === 'warning') {
    return { text: $localize`You have used ${u.pct}:pct:% of this month's allowance (${minutes}:minutes:).`, reached: false };
  }
  const outcome = u.blocked
    ? $localize`New demos are blocked until the allowance resets next month.`
    : $localize`Demos keep running; the extra minutes appear in the billing export.`;
  return { text: $localize`This month's demo minutes are used up (${minutes}:minutes:). ${outcome}:outcome:`, reached: true };
}
