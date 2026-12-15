import { describe, expect, it } from 'vitest';

import {
  addCaption, CAPTION_LINES, encodeChat, encodeTelemetry, parseCaption, parseChat, parseUi, type Caption,
} from '../src/app/messages.ts';

const bytes = (value: unknown): Uint8Array => new TextEncoder().encode(typeof value === 'string' ? value : JSON.stringify(value));

describe('parseCaption', () => {
  it('reads the spec shape {speaker, text, final}', () => {
    expect(parseCaption(bytes({ speaker: 'agent', text: ' Hello ', final: false, id: 'seg-1' }))).toEqual({
      speaker: 'agent', text: 'Hello', final: false, id: 'seg-1',
    });
    expect(parseCaption(bytes({ speaker: 'visitor', text: 'hi' }))?.speaker).toBe('you');
  });

  it('accepts the plain text the Phase 1 worker sends', () => {
    expect(parseCaption(bytes('Welcome to the demo'))).toEqual({ speaker: 'agent', text: 'Welcome to the demo', final: true, id: '' });
  });

  it('drops empty and malformed captions and caps length', () => {
    expect(parseCaption(bytes(''))).toBeNull();
    expect(parseCaption(bytes({ speaker: 'agent', text: 5 }))).toBeNull();
    expect(parseCaption(bytes({ speaker: 'agent', text: 'x'.repeat(900) }))?.text).toHaveLength(500);
  });
});

describe('parseChat and parseUi', () => {
  it('reads chat as JSON or text', () => {
    expect(parseChat(bytes({ text: 'Sure' }))).toBe('Sure');
    expect(parseChat(bytes('Plain'))).toBe('Plain');
    expect(parseChat(bytes([1, 2]))).toBe('[1,2]');
  });

  it('reads known ui messages and rejects the rest', () => {
    expect(parseUi(bytes({ type: 'show_booking', url: 'https://cal.example.test/x' }))).toEqual({
      type: 'show_booking', url: 'https://cal.example.test/x',
    });
    expect(parseUi(bytes({ type: 'show_booking', url: 'javascript:alert(1)' }))).toBeNull();
    expect(parseUi(bytes({ type: 'lead_form' }))).toEqual({ type: 'lead_form' });
    expect(parseUi(bytes({ type: 'end' }))).toEqual({ type: 'end', summary: '' });
    expect(parseUi(bytes({ type: 'recording', active: true }))).toEqual({ type: 'recording', active: true });
    expect(parseUi(bytes({ type: 'lead_captured' }))).toEqual({ type: 'lead_captured' });
    expect(parseUi(bytes({ type: 'booking_made' }))).toEqual({ type: 'booking_made' });
    expect(parseUi(bytes({ type: 'run_script' }))).toBeNull();
    expect(parseUi(bytes('nope'))).toBeNull();
  });
});

describe('encoders', () => {
  it('chat is plain trimmed text, telemetry is JSON', () => {
    expect(new TextDecoder().decode(encodeChat('  hi  '))).toBe('hi');
    expect(JSON.parse(new TextDecoder().decode(encodeTelemetry({ type: 'visibility', visible: false })))).toEqual({
      type: 'visibility', visible: false,
    });
  });
});

describe('addCaption', () => {
  const line = (text: string, extra: Partial<Caption> = {}): Caption => ({ speaker: 'agent', text, final: true, id: '', ...extra });

  it('keeps the last three lines', () => {
    let lines: readonly Caption[] = [];
    for (const text of ['a', 'b', 'c', 'd']) lines = addCaption(lines, line(text));
    expect(lines.map((l) => l.text)).toEqual(['b', 'c', 'd']);
    expect(lines).toHaveLength(CAPTION_LINES);
  });

  it('replaces a segment in place by id, and an unfinished partial without id', () => {
    let lines = addCaption([], line('Hel', { id: 's1', final: false }));
    lines = addCaption(lines, line('Hello', { id: 's1' }));
    expect(lines.map((l) => l.text)).toEqual(['Hello']);
    lines = addCaption(lines, line('Wo', { final: false }));
    lines = addCaption(lines, line('World'));
    expect(lines.map((l) => l.text)).toEqual(['Hello', 'World']);
  });
});
