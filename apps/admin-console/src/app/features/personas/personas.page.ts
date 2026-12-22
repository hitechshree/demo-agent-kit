import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatListModule } from '@angular/material/list';
import { MatSelectModule } from '@angular/material/select';
import { Persona, QualificationField } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import {
  PersonaForm,
  TONES,
  emptyPersonaForm,
  languageVoiceRows,
  personaFormErrors,
  toPersonaForm,
  toPersonaRequest,
  withLanguageVoice,
} from './persona-form';
import { PersonasApi } from './personas.api';

type TextField = 'name' | 'displayTitle' | 'languages' | 'defaultLanguage' | 'tone' | 'greeting' | 'bookingLink';

function valueOf(event: Event): string {
  const t = event.target;
  return t instanceof HTMLInputElement || t instanceof HTMLTextAreaElement ? t.value : '';
}

/** Personas: list on the left, editor on the right (voice preview needs TTS, a later task). Saving is admin+. */
@Component({
  selector: 'da-personas-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    MatButtonModule,
    MatCheckboxModule,
    MatFormFieldModule,
    MatInputModule,
    MatListModule,
    MatSelectModule,
    ProblemBanner,
  ],
  templateUrl: './personas.page.html',
  styles: `
    .layout { display: grid; grid-template-columns: 260px 1fr; gap: 24px; }
    .row { display: flex; gap: 12px; flex-wrap: wrap; }
    .row mat-form-field { flex: 1 1 200px; }
    .question { display: grid; grid-template-columns: 140px 1fr auto auto; gap: 8px; align-items: baseline; }
    .error { color: var(--mat-sys-error); font-size: 12px; }
    .notice { color: var(--mat-sys-primary); }
  `,
})
export class PersonasPage implements OnInit {
  private readonly api = inject(PersonasApi);
  protected readonly auth = inject(AuthService);
  protected readonly tones = TONES;

  protected readonly personas = signal<Persona[]>([]);
  protected readonly selectedId = signal<string | null>(null);
  protected readonly form = signal<PersonaForm>(emptyPersonaForm());
  protected readonly problem = signal<Problem | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly errors = computed(() => personaFormErrors(this.form()));
  protected readonly valid = computed(() => Object.keys(this.errors()).length === 0);
  protected readonly voiceRows = computed(() => languageVoiceRows(this.form()));

  ngOnInit(): void {
    this.api.list().subscribe({
      next: (list) => {
        this.personas.set(list);
        const first = list[0];
        if (first) this.select(first);
      },
      error: (e: unknown) => this.problem.set(toProblem(e)),
    });
  }

  protected select(persona: Persona | null): void {
    this.selectedId.set(persona?.id ?? null);
    this.form.set(persona ? toPersonaForm(persona) : emptyPersonaForm());
    this.notice.set(null);
    this.problem.set(null);
  }

  protected setText(field: TextField, event: Event): void {
    this.setValue(field, valueOf(event));
  }

  protected setValue(field: TextField, value: string): void {
    this.form.update((f) => ({ ...f, [field]: value }));
  }

  protected setLanguageVoice(language: string, event: Event): void {
    this.form.update((f) => ({ ...f, voice: withLanguageVoice(f.voice, language, valueOf(event)) }));
  }

  protected setMaxMinutes(event: Event): void {
    this.form.update((f) => ({ ...f, maxMinutes: Number(valueOf(event)) }));
  }

  protected addQuestion(): void {
    const order = this.form().qualificationFields.length + 1;
    this.updateQuestions((qs) => [...qs, { key: '', question: '', required: false, order }]);
  }

  protected removeQuestion(index: number): void {
    this.updateQuestions((qs) => qs.filter((_, i) => i !== index));
  }

  protected setQuestion(index: number, change: Partial<QualificationField>): void {
    this.updateQuestions((qs) => qs.map((q, i) => (i === index ? { ...q, ...change } : q)));
  }

  protected questionText(index: number, field: 'key' | 'question', event: Event): void {
    this.setQuestion(index, { [field]: valueOf(event) });
  }

  protected save(): void {
    if (!this.valid() || this.saving()) return;
    const body = toPersonaRequest(this.form());
    const id = this.selectedId();
    this.saving.set(true);
    this.problem.set(null);
    (id === null ? this.api.create(body) : this.api.update(id, body)).subscribe({
      next: (saved) => {
        this.personas.update((list) =>
          id === null ? [...list, saved] : list.map((p) => (p.id === saved.id ? saved : p)),
        );
        this.select(saved);
        this.notice.set('Persona saved.');
        this.saving.set(false);
      },
      error: (e: unknown) => {
        this.problem.set(toProblem(e));
        this.saving.set(false);
      },
    });
  }

  private updateQuestions(change: (qs: QualificationField[]) => QualificationField[]): void {
    this.form.update((f) => ({ ...f, qualificationFields: change(f.qualificationFields) }));
  }
}
