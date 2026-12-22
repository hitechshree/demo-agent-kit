/**
 * The 26 supported languages (ADR 0039). Mirror of apps/worker/demo_agent/i18n/languages.py; a worker unit test
 * fails when the two lists drift. `localVoice`: the default local (Piper) voice, or null when the language needs
 * a cloud TTS voice set per persona.
 */
export interface SupportedLanguage {
  code: string;
  name: string;
  localVoice: string | null;
}

export const SUPPORTED_LANGUAGES: readonly SupportedLanguage[] = [
  { code: 'en', name: 'English', localVoice: 'en_US-lessac-medium' },
  { code: 'hi', name: 'Hindi', localVoice: 'hi_IN-pratham-medium' },
  { code: 'as', name: 'Assamese', localVoice: null },
  { code: 'bn', name: 'Bengali', localVoice: null },
  { code: 'brx', name: 'Bodo', localVoice: null },
  { code: 'doi', name: 'Dogri', localVoice: null },
  { code: 'gu', name: 'Gujarati', localVoice: null },
  { code: 'kn', name: 'Kannada', localVoice: null },
  { code: 'ks', name: 'Kashmiri', localVoice: null },
  { code: 'kok', name: 'Konkani', localVoice: null },
  { code: 'mai', name: 'Maithili', localVoice: null },
  { code: 'ml', name: 'Malayalam', localVoice: null },
  { code: 'mni', name: 'Manipuri', localVoice: null },
  { code: 'mr', name: 'Marathi', localVoice: null },
  { code: 'ne', name: 'Nepali', localVoice: 'ne_NP-google-medium' },
  { code: 'or', name: 'Odia', localVoice: null },
  { code: 'pa', name: 'Punjabi', localVoice: null },
  { code: 'sa', name: 'Sanskrit', localVoice: null },
  { code: 'sat', name: 'Santali', localVoice: null },
  { code: 'sd', name: 'Sindhi', localVoice: null },
  { code: 'ta', name: 'Tamil', localVoice: null },
  { code: 'te', name: 'Telugu', localVoice: null },
  { code: 'ur', name: 'Urdu', localVoice: null },
  { code: 'ar', name: 'Arabic', localVoice: 'ar_JO-kareem-medium' },
  { code: 'de', name: 'German', localVoice: 'de_DE-thorsten-medium' },
  { code: 'es', name: 'Spanish', localVoice: 'es_ES-davefx-medium' },
];

export function findLanguage(tag: string): SupportedLanguage | undefined {
  const base = tag.trim().toLowerCase().split('-')[0] ?? '';
  return SUPPORTED_LANGUAGES.find((l) => l.code === base);
}

/** Same rule as Core.Api PersonaVoices and the worker: no path separators, no "..". */
const VOICE_ID = /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$/;

export function isSafeVoiceId(value: string): boolean {
  return VOICE_ID.test(value) && !value.includes('..');
}
