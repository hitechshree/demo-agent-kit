import { JsonObject, JsonValue, Persona, PersonaRequest, QualificationField } from '../../core/api/api.models';

/** Editable persona fields; languages as a comma-separated string. Voice and disclosure are kept as they are. */
export interface PersonaForm {
  name: string;
  displayTitle: string;
  languages: string;
  defaultLanguage: string;
  tone: string;
  greeting: string;
  bookingLink: string;
  /** Kept as loaded so an edit does not reset it (ADR 0026); the console has no provider picker yet. */
  bookingProvider: string | null;
  maxMinutes: number;
  qualificationFields: QualificationField[];
  voice: JsonObject;
  avatarRef: string | null;
  disclosureText: JsonValue;
}

export const TONES = ['friendly_professional', 'formal', 'casual'] as const;
const LANGUAGE = /^[a-z]{2,3}(-[A-Z]{2})?$/;

function asQualificationField(value: JsonValue, index: number): QualificationField | null {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return null;
  const key = value['key'];
  const question = value['question'];
  if (typeof key !== 'string' || typeof question !== 'string') return null;
  const order = value['order'];
  return { key, question, required: value['required'] === true, order: typeof order === 'number' ? order : index + 1 };
}

export function emptyPersonaForm(): PersonaForm {
  return {
    name: '',
    displayTitle: '',
    languages: 'en',
    defaultLanguage: 'en',
    tone: 'friendly_professional',
    greeting: '',
    bookingLink: '',
    bookingProvider: null,
    maxMinutes: 30,
    qualificationFields: [],
    voice: {},
    avatarRef: null,
    disclosureText: null,
  };
}

export function toPersonaForm(p: Persona): PersonaForm {
  return {
    name: p.name,
    displayTitle: p.display_title,
    languages: p.languages.join(', '),
    defaultLanguage: p.default_language,
    tone: p.tone,
    greeting: p.greeting ?? '',
    bookingLink: p.booking_link ?? '',
    bookingProvider: p.booking_provider ?? null,
    maxMinutes: p.max_minutes,
    qualificationFields: p.qualification_fields
      .map(asQualificationField)
      .filter((f): f is QualificationField => f !== null)
      .sort((a, b) => a.order - b.order),
    voice: p.voice,
    avatarRef: p.avatar_ref,
    disclosureText: p.disclosure_text,
  };
}

export function splitLanguages(text: string): string[] {
  return text
    .split(',')
    .map((l) => l.trim())
    .filter((l) => l !== '');
}

/** Field errors matching Core.Api PersonaRequestValidator, keyed by form field. */
export function personaFormErrors(form: PersonaForm): Record<string, string> {
  const errors: Record<string, string> = {};
  const languages = splitLanguages(form.languages);
  if (form.name.trim() === '' || form.name.length > 60) errors['name'] = 'Name is required (max 60).';
  if (form.displayTitle.trim() === '' || form.displayTitle.length > 120) errors['displayTitle'] = 'Title is required (max 120).';
  if (languages.length === 0 || languages.some((l) => !LANGUAGE.test(l))) errors['languages'] = 'Use codes like en, hi, pt-BR.';
  if (!languages.includes(form.defaultLanguage)) errors['defaultLanguage'] = 'Must be one of the languages.';
  if (!(TONES as readonly string[]).includes(form.tone)) errors['tone'] = 'Pick a tone.';
  if (form.greeting.length > 500) errors['greeting'] = 'Max 500 characters.';
  if (form.bookingLink !== '' && !/^https?:\/\/\S+$/.test(form.bookingLink)) errors['bookingLink'] = 'Must be an http(s) URL.';
  if (!Number.isInteger(form.maxMinutes) || form.maxMinutes < 1 || form.maxMinutes > 120) errors['maxMinutes'] = '1-120 minutes.';
  const keys = form.qualificationFields.map((f) => f.key.trim());
  if (keys.some((k) => k === '') || new Set(keys).size !== keys.length) {
    errors['qualificationFields'] = 'Every question needs a unique key.';
  }
  return errors;
}

export function toPersonaRequest(form: PersonaForm): PersonaRequest {
  return {
    name: form.name.trim(),
    display_title: form.displayTitle.trim(),
    avatar_ref: form.avatarRef,
    voice: form.voice,
    languages: splitLanguages(form.languages),
    default_language: form.defaultLanguage,
    tone: form.tone,
    qualification_fields: form.qualificationFields.map((f, i) => ({
      key: f.key.trim(),
      question: f.question,
      required: f.required,
      order: i + 1,
    })),
    greeting: form.greeting === '' ? null : form.greeting,
    disclosure_text: form.disclosureText,
    booking_link: form.bookingLink === '' ? null : form.bookingLink,
    booking_provider: form.bookingProvider,
    max_minutes: form.maxMinutes,
  };
}
