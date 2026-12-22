import { Persona } from '../../core/api/api.models';
import {
  emptyPersonaForm,
  languageVoiceRows,
  personaFormErrors,
  splitLanguages,
  toPersonaForm,
  toPersonaRequest,
  voicesOf,
  withLanguageVoice,
} from './persona-form';
import { SUPPORTED_LANGUAGES, findLanguage, isSafeVoiceId } from './languages';

const persona: Persona = {
  id: 'p1',
  name: 'Ava',
  display_title: 'Product specialist',
  avatar_ref: null,
  voice: { provider: 'fake' },
  languages: ['en', 'hi'],
  default_language: 'en',
  tone: 'formal',
  qualification_fields: [
    { key: 'team_size', question: 'How big is your team?', required: true, order: 2 },
    { key: 'role', question: 'What is your role?', order: 1 },
    'junk',
  ],
  greeting: null,
  disclosure_text: { en: 'I am an AI' },
  booking_link: null,
  max_minutes: 30,
  created_at: '',
};

describe('persona form', () => {
  it('round-trips a persona into a request, keeping voice and disclosure', () => {
    const form = toPersonaForm(persona);
    expect(form.languages).toBe('en, hi');
    expect(form.qualificationFields.map((q) => q.key)).toEqual(['role', 'team_size']);
    expect(personaFormErrors(form)).toEqual({});
    const request = toPersonaRequest({ ...form, greeting: 'Hi', bookingLink: 'https://cal.example/ava' });
    expect(request).toMatchObject({
      name: 'Ava',
      languages: ['en', 'hi'],
      voice: { provider: 'fake' },
      disclosure_text: { en: 'I am an AI' },
      greeting: 'Hi',
      booking_link: 'https://cal.example/ava',
      max_minutes: 30,
    });
    expect(request.qualification_fields).toEqual([
      { key: 'role', question: 'What is your role?', required: false, order: 1 },
      { key: 'team_size', question: 'How big is your team?', required: true, order: 2 },
    ]);
    expect(toPersonaRequest(emptyPersonaForm()).greeting).toBeNull();
    expect(request.booking_provider).toBeNull();
  });

  it('keeps the booking provider of a loaded persona', () => {
    const form = toPersonaForm({ ...persona, booking_link: 'https://calendly.com/ava', booking_provider: 'calendly' });
    expect(toPersonaRequest(form)).toMatchObject({ booking_link: 'https://calendly.com/ava', booking_provider: 'calendly' });
  });

  it('reports validation errors like the API', () => {
    const errors = personaFormErrors({
      ...emptyPersonaForm(),
      languages: 'en, xx_YY',
      defaultLanguage: 'fr',
      tone: 'loud',
      greeting: 'x'.repeat(501),
      bookingLink: 'ftp://x',
      maxMinutes: 0,
      qualificationFields: [
        { key: 'a', question: '', required: false, order: 1 },
        { key: 'a', question: '', required: false, order: 2 },
      ],
    });
    expect(Object.keys(errors).sort()).toEqual(
      ['bookingLink', 'defaultLanguage', 'displayTitle', 'greeting', 'languages', 'maxMinutes', 'name', 'qualificationFields', 'tone'].sort(),
    );
  });

  it('splits languages', () => {
    expect(splitLanguages(' en , ,hi ')).toEqual(['en', 'hi']);
  });

  it('edits per-language voices immutably and drops voices of removed languages', () => {
    const form = { ...toPersonaForm(persona), languages: 'en, hi, ta, pt-BR' };
    const voice = withLanguageVoice(form.voice, 'hi', ' hi_IN-pratham-medium ');
    expect(form.voice).toEqual({ provider: 'fake' });
    expect(voicesOf(voice)).toEqual({ hi: 'hi_IN-pratham-medium' });
    expect(voicesOf(withLanguageVoice(voice, 'hi', ''))).toEqual({});
    const rows = languageVoiceRows({ ...form, voice });
    expect(rows.map((r) => [r.code, r.voiceId])).toEqual([['en', ''], ['hi', 'hi_IN-pratham-medium'], ['ta', ''], ['pt-BR', '']]);
    expect(rows[0]?.hint).toContain('en_US-lessac-medium');
    expect(rows[2]?.hint).toContain('cloud');
    expect(rows[3]?.hint).toContain('not one of the 26');
    const request = toPersonaRequest({ ...form, voice: withLanguageVoice(voice, 'ta', 'ta-IN-x'), languages: 'en, ta' });
    expect(request.voice).toEqual({ provider: 'fake', voices: { ta: 'ta-IN-x' } });
    expect(toPersonaRequest(form).voice).toEqual({ provider: 'fake' });
  });

  it('validates voice ids and ignores malformed voices', () => {
    const form = { ...toPersonaForm(persona), voice: { voices: { hi: '../x' } } };
    expect(personaFormErrors(form)['voices']).toBeDefined();
    expect(personaFormErrors({ ...form, voice: { voices: { ta: 'ok' } } })['voices']).toBeDefined();
    expect(personaFormErrors({ ...form, voice: { voices: { hi: 'ok' } } })['voices']).toBeUndefined();
    expect(voicesOf({ voices: ['x'] })).toEqual({});
    expect(voicesOf({ voices: { hi: 1, en: 'a' } })).toEqual({ en: 'a' });
  });

  it('lists the 26 supported languages', () => {
    expect(SUPPORTED_LANGUAGES.length).toBe(26);
    expect(new Set(SUPPORTED_LANGUAGES.map((l) => l.code)).size).toBe(26);
    expect(findLanguage('HI-in')?.name).toBe('Hindi');
    expect(findLanguage('fr')).toBeUndefined();
    expect(isSafeVoiceId('en-IN-NeerjaNeural')).toBe(true);
    expect(isSafeVoiceId('a..b')).toBe(false);
  });
});
