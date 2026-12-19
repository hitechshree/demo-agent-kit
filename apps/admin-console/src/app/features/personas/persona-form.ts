import { JsonObject, JsonValue, Persona, PersonaRequest, QualificationField } from '../../core/api/api.models';
import { SupportedLanguage, findLanguage, isSafeVoiceId } from './languages';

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
  const voices = voicesOf(form.voice);
  if (Object.entries(voices).some(([lang, id]) => !languages.includes(lang) || !isSafeVoiceId(id))) {
    errors['voices'] = 'Voice ids use letters, digits, _ . : - (one per persona language).';
  }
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
    voice: prunedVoice(form.voice, splitLanguages(form.languages)),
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

/** Per-language TTS voices (`voice.voices`, ADR 0039). Non-string entries are ignored. */
export function voicesOf(voice: JsonObject): Record<string, string> {
  const raw = voice['voices'];
  if (typeof raw !== 'object' || raw === null || Array.isArray(raw)) return {};
  return Object.fromEntries(Object.entries(raw).filter((e): e is [string, string] => typeof e[1] === 'string'));
}

/** New voice object with the voice for `language` set, or removed when `voiceId` is blank. */
export function withLanguageVoice(voice: JsonObject, language: string, voiceId: string): JsonObject {
  const others = Object.entries(voicesOf(voice)).filter(([l]) => l !== language);
  const id = voiceId.trim();
  return { ...voice, voices: Object.fromEntries(id === '' ? others : [...others, [language, id]]) };
}

/** Drops voices for languages the persona no longer has, so the saved object passes server validation. */
function prunedVoice(voice: JsonObject, languages: string[]): JsonObject {
  if (!('voices' in voice)) return voice;
  const voices = Object.fromEntries(Object.entries(voicesOf(voice)).filter(([l]) => languages.includes(l)));
  return { ...voice, voices };
}

export interface LanguageVoiceRow {
  code: string;
  name: string;
  voiceId: string;
  /** Placeholder: the local default voice, or a hint that a cloud voice is needed. */
  hint: string;
}

export function languageVoiceRows(form: PersonaForm): LanguageVoiceRow[] {
  const voices = voicesOf(form.voice);
  return splitLanguages(form.languages).map((code) => {
    const lang: SupportedLanguage | undefined = findLanguage(code);
    return {
      code,
      name: lang?.name ?? code,
      voiceId: voices[code] ?? '',
      hint: lang === undefined
        ? 'not one of the 26 supported languages; replies fall back to English lines'
        : lang.localVoice
          ? `default ${lang.localVoice}`
          : 'needs a cloud TTS voice id',
    };
  });
}
