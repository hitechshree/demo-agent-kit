import { Persona } from '../../core/api/api.models';
import { emptyPersonaForm, personaFormErrors, splitLanguages, toPersonaForm, toPersonaRequest } from './persona-form';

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
});
