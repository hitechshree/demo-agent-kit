import { Injectable, computed, inject, linkedSignal, signal } from '@angular/core';
import { Feature, ForbiddenRule, MapPage, MapRequest } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AppsApi } from './apps.api';
import { MapEditorStore } from './map-editor.store';
import { KeyElement, keyElements, mapDiff, neverPressRule, newFeature, newPage, removePage, renamePageKey } from './map-designer';

const EMPTY: MapRequest = { notes: null, pages: [], features: [] };

/**
 * Visual product map editor state, layered on {@link MapEditorStore}: the editor's JSON text stays the single source
 * of truth (same validation, save with If-Match / new draft, publish); visual edits rewrite that text. Forbidden
 * rules are per app and change at once through the forbidden-rules API (admin+), not through a map version.
 */
@Injectable()
export class MapDesignerStore {
  private readonly api = inject(AppsApi);
  readonly editor = inject(MapEditorStore);

  readonly selectedKey = signal<string | null>(null);
  /** The app's forbidden rules, as returned with the loaded map, plus rules added here. */
  readonly rules = linkedSignal<ForbiddenRule[]>(() => this.editor.current()?.map.forbidden_rules ?? []);
  readonly published = signal<MapRequest | null>(null);
  readonly ruleProblem = signal<Problem | null>(null);

  /** What a visual edit wrote last; shown while that write fails the schema (e.g. an empty title). */
  private readonly written = signal<MapRequest>(EMPTY);

  /** The map in the editor: the parsed JSON when it passes the schema, else the last visual write. */
  readonly map = computed<MapRequest>(() => this.editor.validation().value ?? this.written());
  readonly selected = computed<MapPage | null>(() => {
    const pages = this.map().pages;
    return pages.find((p) => p.page_key === this.selectedKey()) ?? pages[0] ?? null;
  });
  readonly selectedFeatures = computed(() => {
    const page = this.selected();
    return page ? this.map().features.map((f, index) => ({ f, index })).filter((x) => x.f.page_keys.includes(page.page_key)) : [];
  });
  readonly elements = computed<KeyElement[]>(() => {
    const page = this.selected();
    return page ? keyElements(page) : [];
  });
  readonly diff = computed(() => {
    const base = this.published();
    return base ? mapDiff(this.map(), base) : null;
  });

  load(appId: string, version: number): void {
    this.editor.load(appId, version);
    this.api.maps(appId).subscribe({
      next: (versions) => {
        const published = versions.find((v) => v.status === 'published');
        if (!published) return;
        this.api.map(appId, published.version).subscribe({
          next: (v) => this.published.set({ notes: v.map.notes, pages: v.map.pages, features: v.map.features }),
          error: (e: unknown) => this.ruleProblem.set(toProblem(e)),
        });
      },
      error: (e: unknown) => this.ruleProblem.set(toProblem(e)),
    });
  }

  select(key: string): void {
    this.selectedKey.set(key);
  }

  updatePage(patch: Partial<MapPage>): void {
    const page = this.selected();
    if (!page) return;
    let next = this.map();
    if (patch.page_key !== undefined && patch.page_key !== page.page_key) {
      next = renamePageKey(next, page.page_key, patch.page_key);
      this.selectedKey.set(patch.page_key);
    }
    const key = patch.page_key ?? page.page_key;
    this.write({ ...next, pages: next.pages.map((p) => (p.page_key === key ? { ...p, ...patch } : p)) });
  }

  addPage(): void {
    const page = newPage(this.map().pages);
    this.write({ ...this.map(), pages: [...this.map().pages, page] });
    this.selectedKey.set(page.page_key);
  }

  removeSelectedPage(): void {
    const page = this.selected();
    if (!page) return;
    this.write(removePage(this.map(), page.page_key));
    this.selectedKey.set(null);
  }

  addElement(element: KeyElement): void {
    const page = this.selected();
    if (!page || element.role.trim() === '' || element.name.trim() === '') return;
    const entry = { role: element.role.trim(), name: element.name.trim(), ...(element.note ? { note: element.note } : {}) };
    const existing = Array.isArray(page.key_elements) ? page.key_elements : [];
    this.updatePage({ key_elements: [...existing, entry] });
  }

  addFeature(): void {
    const page = this.selected();
    if (!page) return;
    this.write({ ...this.map(), features: [...this.map().features, newFeature(page.page_key, this.map().features)] });
  }

  updateFeature(index: number, patch: Partial<Feature>): void {
    this.write({ ...this.map(), features: this.map().features.map((f, i) => (i === index ? { ...f, ...patch } : f)) });
  }

  removeFeature(index: number): void {
    this.write({ ...this.map(), features: this.map().features.filter((_, i) => i !== index) });
  }

  /** Adds an element forbidden rule (admin+). It applies to live sessions at once. */
  markNeverPress(element: KeyElement, reason: string): void {
    const appId = this.editor.appId();
    if (appId === '' || reason.trim() === '') return;
    this.ruleProblem.set(null);
    this.api.addRule(appId, neverPressRule(element, reason.trim())).subscribe({
      next: (rule) => this.rules.update((list) => [...list, rule]),
      error: (e: unknown) => this.ruleProblem.set(toProblem(e)),
    });
  }

  private write(map: MapRequest): void {
    this.written.set(map);
    this.editor.edit(JSON.stringify(map, null, 2));
  }
}
