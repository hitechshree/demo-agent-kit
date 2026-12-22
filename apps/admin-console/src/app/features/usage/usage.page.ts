import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCardModule } from '@angular/material/card';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSlideToggleChange, MatSlideToggleModule } from '@angular/material/slide-toggle';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { usageMessage } from './usage-banner';
import { UsageApi, UsageCurrent } from './usage.api';

const MONTH = /^\d{4}-(0[1-9]|1[0-2])$/;

/** True for a `YYYY-MM` month, the format the export endpoint accepts. */
export function isMonth(value: string): boolean {
  return MONTH.test(value);
}

/** Hands a blob to the browser as a file download. */
export function saveBlob(blob: Blob, filename: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  link.click();
  URL.revokeObjectURL(url);
}

/**
 * Usage & billing (06-frontend.md 3.1 Settings, ADR 0027): this month's minutes against the plan allowance, the hard
 * stop (owner only) and the monthly billing CSV (admin+). Viewers see the numbers only.
 */
@Component({
  selector: 'da-usage-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    DatePipe,
    DecimalPipe,
    MatButtonModule,
    MatCardModule,
    MatFormFieldModule,
    MatInputModule,
    MatProgressBarModule,
    MatSlideToggleModule,
    ProblemBanner,
  ],
  templateUrl: './usage.page.html',
  styles: `
    .cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr)); gap: 16px; }
    .figures { display: grid; grid-template-columns: max-content 1fr; gap: 4px 16px; margin: 12px 0 0; }
    .figures dt { color: var(--mat-sys-on-surface-variant); }
    .figures dd { margin: 0; }
    .export { display: flex; gap: 12px; align-items: baseline; flex-wrap: wrap; }
    .hint { color: var(--mat-sys-on-surface-variant); font-size: 13px; }
    .notice { color: var(--mat-sys-primary); }
  `,
})
export class UsagePage implements OnInit {
  private readonly api = inject(UsageApi);
  protected readonly auth = inject(AuthService);

  protected readonly usage = signal<UsageCurrent | null>(null);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly exporting = signal(false);
  protected readonly exportMonth = signal('');

  protected readonly message = computed(() => usageMessage(this.usage()));
  protected readonly barValue = computed(() => Math.min(100, this.usage()?.pct ?? 0));
  protected readonly monthValid = computed(() => isMonth(this.exportMonth()));

  ngOnInit(): void {
    this.api.current().subscribe({
      next: (u) => {
        this.usage.set(u);
        if (this.exportMonth() === '') this.exportMonth.set(u.month);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  protected setMonth(event: Event): void {
    const t = event.target;
    this.exportMonth.set(t instanceof HTMLInputElement ? t.value : '');
  }

  protected toggleHardStop(change: MatSlideToggleChange): void {
    if (!this.auth.can('owner') || this.saving()) return;
    this.saving.set(true);
    this.problem.set(null);
    this.notice.set(null);
    this.api.setHardStop(change.checked).subscribe({
      next: (u) => {
        this.usage.set(u);
        this.notice.set(u.hard_stop ? $localize`Hard stop is on.` : $localize`Hard stop is off.`);
        this.saving.set(false);
      },
      error: (e: unknown) => {
        change.source.checked = !change.checked;
        this.problem.set(toProblem(e));
        this.saving.set(false);
      },
    });
  }

  protected exportCsv(): void {
    const month = this.exportMonth();
    if (!this.auth.can('admin') || !isMonth(month) || this.exporting()) return;
    this.exporting.set(true);
    this.problem.set(null);
    this.api.exportCsv(month).subscribe({
      next: (blob) => {
        saveBlob(blob, `usage-${month}.csv`);
        this.exporting.set(false);
      },
      error: (e: unknown) => {
        this.problem.set(toProblem(e));
        this.exporting.set(false);
      },
    });
  }
}
