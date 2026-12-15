import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { Brief, JsonValue } from '../../core/api/api.models';

function label(item: string | Record<string, JsonValue>): string {
  if (typeof item === 'string') return item;
  for (const key of ['text', 'question', 'name', 'feature', 'page_key']) {
    const value = item[key];
    if (typeof value === 'string') return value;
  }
  return JSON.stringify(item);
}

/** Read-only view of a session brief (messages/brief.json); an empty state until PostProcessing has written it. */
@Component({
  selector: 'da-brief-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (brief(); as b) {
      <dl class="brief" data-testid="brief">
        <dt>Lead score</dt><dd>{{ b.lead_score ?? '' }}</dd>
        <dt>Summary</dt><dd>{{ b.summary ?? '' }}</dd>
        @if (b.use_case) { <dt>Use case</dt><dd>{{ b.use_case }}</dd> }
        @if (b.buyer; as buyer) {
          <dt>Buyer</dt>
          <dd>{{ buyer.name ?? '' }} {{ buyer.role ? '(' + buyer.role + ')' : '' }} {{ buyer.email_masked ?? '' }}</dd>
        }
        @if (b.next_step) { <dt>Next step</dt><dd>{{ b.next_step }}</dd> }
        @for (group of lists(); track group.title) {
          @if (group.items.length > 0) {
            <dt>{{ group.title }}</dt>
            <dd><ul>@for (item of group.items; track $index) { <li>{{ item }}</li> }</ul></dd>
          }
        }
      </dl>
    } @else {
      <p class="empty" data-testid="no-brief" i18n>The brief is not ready yet.</p>
    }
  `,
  styles: `
    dt { font-weight: 600; margin-top: 8px; }
    dd { margin: 0; }
    .empty { color: var(--mat-sys-on-surface-variant); }
  `,
})
export class BriefPanel {
  readonly brief = input<Brief | null>(null);
  protected readonly lists = computed(() => {
    const b = this.brief();
    if (!b) return [];
    return [
      { title: 'Lead score reasons', items: b.lead_score_reasons ?? [] },
      { title: 'Features viewed', items: (b.features_viewed ?? []).map(label) },
      { title: 'Questions', items: (b.questions ?? []).map(label) },
      { title: 'Objections', items: (b.objections ?? []).map(label) },
      { title: 'Open questions', items: (b.open_questions ?? []).map(label) },
    ];
  });
}
