import { Injectable, computed, inject, signal } from '@angular/core';
import { forkJoin } from 'rxjs';
import { MapSummary, VersionedMap } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AppsApi } from './apps.api';
import { MapIssue, problemToIssues, toEditorText, validateMapText } from './map-validation';

/**
 * Product map JSON editor state. Drafts are saved with If-Match (optimistic concurrency); editing a published or
 * archived version saves a new draft as the next version. Publish is allowed only for a saved, valid draft.
 */
@Injectable()
export class MapEditorStore {
  private readonly api = inject(AppsApi);

  readonly appId = signal('');
  readonly current = signal<VersionedMap | null>(null);
  readonly versions = signal<MapSummary[]>([]);
  readonly text = signal('');
  readonly savedText = signal('');
  readonly loading = signal(false);
  readonly busy = signal(false);
  readonly problem = signal<Problem | null>(null);
  readonly serverIssues = signal<MapIssue[]>([]);
  readonly notice = signal<string | null>(null);

  readonly validation = computed(() => validateMapText(this.text()));
  readonly issues = computed(() => [...this.validation().issues, ...this.serverIssues()]);
  readonly blocking = computed(() => this.validation().issues.filter((i) => i.severity === 'error'));
  readonly dirty = computed(() => this.text() !== this.savedText());
  readonly isDraft = computed(() => this.current()?.map.status === 'draft');
  readonly nextVersion = computed(() => Math.max(0, ...this.versions().map((v) => v.version)) + 1);
  readonly canSave = computed(() => this.dirty() && this.blocking().length === 0 && !this.busy());
  readonly canPublish = computed(
    () => this.isDraft() && !this.dirty() && this.validation().issues.length === 0 && !this.busy(),
  );

  load(appId: string, version: number): void {
    this.appId.set(appId);
    this.loading.set(true);
    this.problem.set(null);
    forkJoin({ map: this.api.map(appId, version), versions: this.api.maps(appId) }).subscribe({
      next: ({ map, versions }) => {
        this.versions.set(versions);
        this.accept(map);
        this.loading.set(false);
      },
      error: (e: unknown) => {
        this.problem.set(toProblem(e));
        this.loading.set(false);
      },
    });
  }

  edit(text: string): void {
    this.text.set(text);
    this.serverIssues.set([]);
    this.notice.set(null);
  }

  /** Saves the draft in place, or a new draft version when the loaded version is not a draft. Emits the saved version. */
  save(onSaved?: (version: number) => void): void {
    const current = this.current();
    const value = this.validation().value;
    if (!current || !value || !this.canSave()) return;
    const asNew = current.map.status !== 'draft';
    const version = asNew ? this.nextVersion() : current.map.version;
    this.run(this.api.saveDraft(this.appId(), version, value, asNew ? null : current.etag), (saved) => {
      if (asNew) this.versions.update((list) => [this.summary(saved), ...list]);
      this.notice.set(asNew ? `Saved as draft version ${saved.map.version}.` : 'Draft saved.');
      onSaved?.(saved.map.version);
    });
  }

  publish(): void {
    const current = this.current();
    if (!current || !this.canPublish()) return;
    this.run(this.api.publish(this.appId(), current.map.version), (published) => {
      this.versions.update((list) =>
        list.map((v) =>
          v.version === published.map.version
            ? this.summary(published)
            : v.status === 'published' ? { ...v, status: 'archived' } : v,
        ),
      );
      this.notice.set(`Version ${published.map.version} published.`);
    });
  }

  private run(request: ReturnType<AppsApi['publish']>, done: (map: VersionedMap) => void): void {
    this.busy.set(true);
    this.problem.set(null);
    this.serverIssues.set([]);
    request.subscribe({
      next: (map) => {
        this.accept(map);
        this.busy.set(false);
        done(map);
      },
      error: (e: unknown) => {
        const problem = toProblem(e);
        this.problem.set(problem);
        this.serverIssues.set(problemToIssues(problem.errors));
        this.busy.set(false);
      },
    });
  }

  private accept(map: VersionedMap): void {
    const text = toEditorText(map.map);
    this.current.set(map);
    this.text.set(text);
    this.savedText.set(text);
  }

  private summary(v: VersionedMap): MapSummary {
    const m = v.map;
    return {
      id: m.id,
      version: m.version,
      status: m.status,
      source: m.source,
      notes: m.notes,
      created_at: m.created_at,
      published_at: m.published_at,
    };
  }
}
