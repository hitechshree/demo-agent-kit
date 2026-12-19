import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, numberAttribute, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { Router, RouterLink } from '@angular/router';
import { Feature, MapPage } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { KeyElement, diffCount, isNeverPress } from './map-designer';
import { MapDesignerStore } from './map-designer.store';
import { MapEditorStore } from './map-editor.store';

function valueOf(event: Event): string {
  const target = event.target;
  return target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement || target instanceof HTMLSelectElement
    ? target.value
    : '';
}

/**
 * Apps > Product map, visual editor (06-frontend.md 3.2): page list, the selected page's element boxes, page fields
 * and the features on the page; mark an element never-press; diff vs the published version; save and publish.
 */
@Component({
  selector: 'da-map-designer-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [MapEditorStore, MapDesignerStore],
  imports: [FormsModule, MatButtonModule, MatChipsModule, MatProgressBarModule, ProblemBanner, RouterLink],
  templateUrl: './map-designer.page.html',
  styleUrl: './map-designer.page.scss',
})
export class MapDesignerPage implements OnInit {
  readonly appId = input.required<string>();
  readonly version = input.required({ transform: numberAttribute });

  protected readonly store = inject(MapDesignerStore);
  protected readonly editor = this.store.editor;
  protected readonly auth = inject(AuthService);
  private readonly router = inject(Router);

  protected readonly marking = signal<KeyElement | null>(null);
  protected readonly reason = signal('');
  protected readonly newRole = signal('button');
  protected readonly newName = signal('');
  protected readonly changes = computed(() => {
    const d = this.store.diff();
    return d ? diffCount(d) : null;
  });
  protected readonly readOnly = computed(() => !this.auth.can('editor'));

  ngOnInit(): void {
    this.store.load(this.appId(), this.version());
  }

  protected neverPress(element: KeyElement): boolean {
    return isNeverPress(element, this.store.rules());
  }

  protected setPage(field: keyof Pick<MapPage, 'page_key' | 'title' | 'url_pattern' | 'purpose'>, event: Event): void {
    this.store.updatePage({ [field]: valueOf(event) });
  }

  protected feature(index: number, field: 'name' | 'description' | 'talking_points' | 'priority', event: Event): void {
    const value = valueOf(event);
    const patch: Partial<Feature> =
      field === 'talking_points'
        ? { talking_points: value.split('\n').map((l) => l.trim()).filter((l) => l !== '') }
        : field === 'priority'
          ? { priority: Number(value) }
          : { [field]: value };
    this.store.updateFeature(index, patch);
  }

  protected addElement(): void {
    this.store.addElement({ role: this.newRole(), name: this.newName(), note: null });
    this.newName.set('');
  }

  protected confirmNeverPress(): void {
    const element = this.marking();
    if (!element || this.reason().trim() === '') return;
    this.store.markNeverPress(element, this.reason());
    this.marking.set(null);
    this.reason.set('');
  }

  protected save(): void {
    this.editor.save((saved) => {
      if (saved !== this.version()) void this.router.navigate(['/apps', this.appId(), 'maps', saved, 'visual']);
    });
  }
}
