import { session } from '../../../testing/fakes';
import { csvField, sessionsToCsv } from './csv';

describe('csv', () => {
  it('quotes separators and neutralises formulas', () => {
    expect(csvField('a,b')).toBe('"a,b"');
    expect(csvField('say "hi"')).toBe('"say ""hi"""');
    expect(csvField('=SUM(A1)')).toBe("'=SUM(A1)");
    expect(csvField(null)).toBe('');
    expect(csvField(42)).toBe('42');
  });

  it('exports sessions without emails', () => {
    const csv = sessionsToCsv([session(), session({ id: 's2', visitor: null, started_at: null, lead_score: null })]);
    const lines = csv.trimEnd().split('\r\n');
    expect(lines[0]).toBe('started,visitor,company,channel,language,duration_s,lead_score,end_reason,status');
    expect(lines[1]).toBe('2026-12-01T10:00:00Z,Priya,Acme,widget,en,300,hot,visitor_left,ended');
    expect(lines[2]).toBe('2026-12-01T10:00:00Z,,,widget,en,300,,visitor_left,ended');
    expect(csv).not.toContain('acme.com');
  });
});
