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
import { CreatedLink, LinkSummary, TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { downloadFile } from '../../shared/download';
import { ProblemBanner } from '../../shared/problem-banner';
import { AppsApi } from '../apps/apps.api';
import { LinksApi } from './links.api';
import { BULK_TEMPLATE, linkLabel, linkState } from './links.model';

function orNull(value: string): string | null {
  const t = value.trim();
  return t === '' ? null : t;
}

/** Links: create a personal demo link (prefill), bulk CSV, list with uses and expiry (06-frontend.md 3.2). Editor+. */
@Component({
  selector: 'da-links-page',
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
  templateUrl: './links.page.html',
  styles: `
    .row { display: flex; gap: 12px; flex-wrap: wrap; align-items: center; }
    .card { border: 1px solid var(--mat-sys-outline-variant); border-radius: 8px; padding: 12px 16px; margin: 12px 0; }
    .created { background: var(--mat-sys-primary-container); padding: 8px 12px; border-radius: 6px; word-break: break-all; }
    table { width: 100%; } .hint, .empty { color: var(--mat-sys-on-surface-variant); }
  `,
})
export class LinksPage implements OnInit {
  private readonly api = inject(LinksApi);
  private readonly apps = inject(AppsApi);
  protected readonly auth = inject(AuthService);

  protected readonly appList = signal<TargetApp[]>([]);
  protected readonly appId = signal<string | null>(null);
  protected readonly links = signal<LinkSummary[]>([]);
  protected readonly loaded = signal(false);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Problem | null>(null);
  protected readonly created = signal<CreatedLink | null>(null);
  protected readonly copied = signal(false);
  protected readonly bulkDone = signal<string | null>(null);

  protected readonly name = signal('');
  protected readonly email = signal('');
  protected readonly company = signal('');
  protected readonly role = signal('');
  protected readonly reason = signal('');
  protected readonly days = signal(14);
  protected readonly maxUses = signal(5);
  protected readonly bulkFile = signal<File | null>(null);

  protected readonly limitsValid = computed(() => this.days() >= 1 && this.days() <= 90 && this.maxUses() >= 1 && this.maxUses() <= 100);
  protected readonly label = linkLabel;
  protected readonly columns = ['who', 'email', 'created', 'uses', 'expires', 'state'];
  private readonly now = new Date();

  ngOnInit(): void {
    this.apps.list().subscribe({
      next: (apps) => {
        this.appList.set(apps);
        this.appId.set(apps[0]?.id ?? null);
        this.reload();
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  protected state(link: LinkSummary): string {
    return linkState(link, this.now);
  }

  protected chooseApp(id: string): void {
    this.appId.set(id);
    this.created.set(null);
    this.reload();
  }

  protected create(): void {
    const appId = this.appId();
    if (appId === null || !this.limitsValid()) return;
    const prefill = {
      name: orNull(this.name()),
      email: orNull(this.email()),
      company: orNull(this.company()),
      role: orNull(this.role()),
      reason_contacted: orNull(this.reason()),
    };
    const hasPrefill = Object.values(prefill).some((v) => v !== null);
    this.run(
      this.api.create({ app_id: appId, prefill: hasPrefill ? prefill : null, expires_in_days: this.days(), max_uses: this.maxUses() }),
      (link) => {
        this.created.set(link);
        this.copied.set(false);
        for (const s of [this.name, this.email, this.company, this.role, this.reason]) s.set('');
        this.reload();
      },
    );
  }

  protected async copy(url: string): Promise<void> {
    await navigator.clipboard.writeText(url);
    this.copied.set(true);
  }

  protected pickFile(event: Event): void {
    const file = event.target instanceof HTMLInputElement ? event.target.files?.item(0) ?? null : null;
    this.bulkFile.set(file);
  }

  protected bulk(): void {
    const appId = this.appId();
    const file = this.bulkFile();
    if (appId === null || file === null || !this.limitsValid()) return;
    this.run(this.api.bulk(file, appId, this.days(), this.maxUses()), (csv) => {
      downloadFile(csv, 'demo-links.csv');
      this.bulkDone.set(`Links created for ${file.name}; demo-links.csv downloaded.`);
      this.reload();
    });
  }

  protected downloadTemplate(): void {
    downloadFile(BULK_TEMPLATE, 'links-template.csv');
  }

  private reload(): void {
    this.api.list(this.appId()).subscribe({
      next: (links) => {
        this.links.set(links);
        this.loaded.set(true);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  private run<T>(request: Observable<T>, done: (value: T) => void): void {
    this.busy.set(true);
    this.problem.set(null);
    this.bulkDone.set(null);
    request.subscribe({
      next: (value) => {
        this.busy.set(false);
        done(value);
      },
      error: (e: unknown) => {
        this.problem.set(toProblem(e));
        this.busy.set(false);
      },
    });
  }
}
