import { Injectable, computed, inject, signal } from '@angular/core';
import { Observable } from 'rxjs';
import { AppRequest, CredentialsRequest, JsonObject, OnboardingStatus, TargetApp } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AppsApi, MapImportResult } from '../apps/apps.api';
import { nextStep, timeToLive } from './onboarding.model';

/** Parses a product map import document; returns an error message instead of throwing. */
export function parseMapDocument(text: string): { value: JsonObject | null; error: string | null } {
  try {
    const parsed: unknown = JSON.parse(text);
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      return { value: null, error: 'The document must be a JSON object.' };
    }
    return { value: parsed as JsonObject, error: null };
  } catch (e: unknown) {
    return { value: null, error: e instanceof Error ? e.message : 'Invalid JSON.' };
  }
}

/** Onboarding wizard state: the tenant's apps, the selected app's checklist and the step actions. */
@Injectable()
export class OnboardingStore {
  private readonly api = inject(AppsApi);

  readonly apps = signal<TargetApp[]>([]);
  readonly appId = signal<string | null>(null);
  readonly status = signal<OnboardingStatus | null>(null);
  readonly loaded = signal(false);
  readonly busy = signal(false);
  readonly problem = signal<Problem | null>(null);
  readonly notice = signal<string | null>(null);
  readonly lastImport = signal<MapImportResult | null>(null);

  readonly app = computed(() => this.apps().find((a) => a.id === this.appId()) ?? null);
  readonly tracker = computed(() => {
    const s = this.status();
    return s ? timeToLive(s) : null;
  });
  readonly next = computed(() => {
    const s = this.status();
    return s ? nextStep(s) : 'app';
  });
  readonly progressPct = computed(() => {
    const s = this.status();
    return s ? Math.round((s.completed_steps / s.total_steps) * 100) : 0;
  });

  /** Loads the apps and selects `appId` (or the newest app that is not live yet, else the first). */
  load(appId: string | null): void {
    this.problem.set(null);
    this.api.list().subscribe({
      next: (apps) => {
        this.apps.set(apps);
        this.loaded.set(true);
        const pick = appId ?? apps.find((a) => a.status !== 'ready')?.id ?? apps[0]?.id ?? null;
        this.select(pick);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  select(appId: string | null): void {
    this.appId.set(appId);
    this.status.set(null);
    this.lastImport.set(null);
    this.notice.set(null);
    if (appId !== null) this.refresh();
  }

  refresh(): void {
    const id = this.appId();
    if (id === null) return;
    this.api.onboarding(id).subscribe({
      next: (status) => this.status.set(status),
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  createApp(body: AppRequest, done?: (app: TargetApp) => void): void {
    this.run(this.api.create(body), (app) => {
      this.apps.update((list) => [...list, app]);
      this.select(app.id);
      this.notice.set(`App "${app.name}" created.`);
      done?.(app);
    });
  }

  saveCredentials(body: CredentialsRequest, done?: () => void): void {
    const id = this.appId();
    if (id === null) return;
    this.run(this.api.setCredentials(id, body), () => {
      this.apps.update((list) => list.map((a) => (a.id === id ? { ...a, has_credentials: true } : a)));
      this.notice.set('Demo account stored.');
      this.refresh();
      done?.();
    });
  }

  importMap(text: string): void {
    const id = this.appId();
    const parsed = parseMapDocument(text);
    if (id === null) return;
    if (parsed.value === null) {
      this.problem.set({ type: 'about:blank', title: 'Invalid map document', status: 0, detail: parsed.error, errors: null });
      return;
    }
    this.run(this.api.importMap(id, parsed.value), (result) => {
      this.lastImport.set(result);
      this.notice.set(`Imported as draft version ${result.map.version}. Review and publish it in the map editor.`);
      this.refresh();
    });
  }

  private run<T>(request: Observable<T>, done: (value: T) => void): void {
    this.busy.set(true);
    this.problem.set(null);
    this.notice.set(null);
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
