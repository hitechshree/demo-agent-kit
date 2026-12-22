import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  OnInit,
  computed,
  inject,
  input,
  numberAttribute,
  viewChild,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { MapEditorStore } from './map-editor.store';
import { MapIssue } from './map-validation';

/** Product map JSON editor with inline validation, save-as-draft and publish (06-frontend.md 3.2, Apps > Product map). */
@Component({
  selector: 'da-map-editor-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [MapEditorStore],
  imports: [MatButtonModule, MatChipsModule, MatProgressBarModule, RouterLink, ProblemBanner],
  template: `
    <a [routerLink]="['/apps', appId()]" i18n>&larr; App overview</a>
    <a class="visual" [routerLink]="['/apps', appId(), 'maps', version(), 'visual']" data-testid="visual-view" i18n>Visual editor</a>
    @if (store.loading()) {
      <mat-progress-bar mode="indeterminate" />
    }
    <da-problem-banner [problem]="store.problem()" />
    @if (store.current(); as current) {
      <header class="head">
        <h1>
          <span i18n>Product map v{{ current.map.version }}</span>
          <mat-chip data-testid="map-status">{{ current.map.status }}</mat-chip>
        </h1>
        <div class="actions">
          @if (auth.can('editor')) {
            <button mat-stroked-button (click)="save()" [disabled]="!store.canSave()" data-testid="save">
              {{ store.isDraft() ? 'Save draft' : 'Save as draft v' + store.nextVersion() }}
            </button>
          }
          @if (auth.can('admin')) {
            <button mat-flat-button (click)="store.publish()" [disabled]="!store.canPublish()" data-testid="publish" i18n>
              Publish
            </button>
          }
        </div>
      </header>
      @if (!store.isDraft()) {
        <p class="hint" i18n>This version is {{ current.map.status }} and read-only; saving creates a new draft.</p>
      }
      @if (store.notice(); as notice) {
        <p class="notice" role="status" data-testid="notice">{{ notice }}</p>
      }
      <div class="editor">
        <textarea
          #editor
          spellcheck="false"
          aria-label="Product map JSON"
          data-testid="map-json"
          [readOnly]="!auth.can('editor')"
          [value]="store.text()"
          (input)="onInput($event)"
        ></textarea>
        <aside class="issues" data-testid="issues">
          <h2>{{ summary() }}</h2>
          <ul>
            @for (issue of store.issues(); track $index) {
              <li [class.publish]="issue.severity === 'publish'">
                <button type="button" (click)="reveal(issue)" [disabled]="issue.line === null">
                  <code>{{ issue.path }}</code> {{ issue.message }}
                  @if (issue.line !== null) { <span class="line">(line {{ issue.line }})</span> }
                </button>
              </li>
            }
          </ul>
        </aside>
      </div>
    }
  `,
  styles: `
    .visual { margin-left: 16px; }
    .head { display: flex; justify-content: space-between; align-items: center; gap: 16px; }
    h1 { display: flex; gap: 12px; align-items: center; }
    .actions { display: flex; gap: 8px; }
    .editor { display: grid; grid-template-columns: minmax(0, 3fr) minmax(0, 2fr); gap: 16px; }
    textarea { width: 100%; min-height: 60vh; font-family: ui-monospace, monospace; font-size: 13px; tab-size: 2; }
    .issues ul { list-style: none; padding: 0; }
    .issues button { border: 0; background: none; text-align: left; font: inherit; color: var(--mat-sys-error); padding: 2px 0; }
    .issues .publish button { color: var(--mat-sys-tertiary); }
    .hint, .line { color: var(--mat-sys-on-surface-variant); }
    .notice { color: var(--mat-sys-primary); }
  `,
})
export class MapEditorPage implements OnInit {
  readonly appId = input.required<string>();
  readonly version = input.required({ transform: numberAttribute });

  protected readonly store = inject(MapEditorStore);
  protected readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly editor = viewChild<ElementRef<HTMLTextAreaElement>>('editor');

  protected readonly summary = computed(() => {
    const issues = this.store.issues();
    const errors = issues.filter((i) => i.severity === 'error').length;
    const publish = issues.length - errors;
    if (issues.length === 0) return 'Valid: ready to save and publish';
    return `${errors} error(s), ${publish} publish blocker(s)`;
  });

  ngOnInit(): void {
    this.store.load(this.appId(), this.version());
  }

  protected onInput(event: Event): void {
    if (event.target instanceof HTMLTextAreaElement) this.store.edit(event.target.value);
  }

  protected save(): void {
    this.store.save((saved) => {
      if (saved !== this.version()) void this.router.navigate(['/apps', this.appId(), 'maps', saved]);
    });
  }

  /** Puts the caret at the start of the issue's line. */
  protected reveal(issue: MapIssue): void {
    const area = this.editor()?.nativeElement;
    if (!area || issue.line === null) return;
    const lines = area.value.split('\n');
    const offset = lines.slice(0, issue.line - 1).reduce((sum, l) => sum + l.length + 1, 0);
    area.focus();
    area.setSelectionRange(offset, offset + (lines[issue.line - 1]?.length ?? 0));
  }
}
