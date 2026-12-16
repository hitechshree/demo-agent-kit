import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import { MAX_PERSONA_NAME_CHARS, parseStageMessage, sameOriginUrl } from '../src/stage.ts';
import { avatarInitial, DEFAULT_PERSONA_NAME, initialState, pausedText, reduce } from '../src/state.ts';

const ORIGIN = 'https://demo.example.test';
const enc = (v: unknown): Uint8Array => new TextEncoder().encode(JSON.stringify(v));
const msg = (v: unknown) => parseStageMessage(enc(v), ORIGIN);

describe('parseStageMessage', () => {
  it('parses persona, presence and slide messages', () => {
    assert.deepEqual(msg({ type: 'persona', name: '  Eva  ' }), { kind: 'persona', name: 'Eva' });
    assert.equal(msg({ type: 'persona', name: 'x'.repeat(90) })?.kind, 'persona');
    const long = msg({ type: 'persona', name: 'x'.repeat(90) });
    assert.equal(long?.kind === 'persona' ? long.name.length : 0, MAX_PERSONA_NAME_CHARS);
    assert.deepEqual(msg({ type: 'presence', state: 'paused' }), { kind: 'presence', state: 'paused' });
    assert.deepEqual(msg({ type: 'presence', state: 'active' }), { kind: 'presence', state: 'active' });
    assert.deepEqual(msg({ type: 'slide', deck_id: 'd1', slide_index: 2, url: '/v1/decks/d1/slides/2.png' }), {
      kind: 'slide',
      deckId: 'd1',
      index: 2,
      url: `${ORIGIN}/v1/decks/d1/slides/2.png`,
      count: null,
      nextUrl: null,
    });
    assert.deepEqual(msg({ type: 'slide', deck_id: 'd1', slide_index: -1 }), { kind: 'product' });
  });

  it('rejects malformed, unknown and cross-origin messages', () => {
    for (const bad of [
      { type: 'persona', name: '   ' },
      { type: 'persona' },
      { type: 'presence', state: 'sleeping' },
      { type: 'slide', deck_id: '', slide_index: 1, url: '/a.png' },
      { type: 'slide', deck_id: 'x'.repeat(65), slide_index: 1, url: '/a.png' },
      { type: 'slide', deck_id: 'd', slide_index: 1.5, url: '/a.png' },
      { type: 'slide', deck_id: 'd', slide_index: -2, url: '/a.png' },
      { type: 'slide', deck_id: 'd', slide_index: '1', url: '/a.png' },
      { type: 'slide', deck_id: 'd', slide_index: 1 },
      { type: 'slide', deck_id: 'd', slide_index: 1, url: 'https://evil.test/a.png' },
      { type: 'slide', deck_id: 'd', slide_index: 1, url: '//evil.test/a.png' },
      { type: 'slide', deck_id: 'd', slide_index: 1, url: 'javascript:alert(1)' },
      { type: 'stage_ready', first_frame_ms: 3 },
      'text',
      null,
    ]) {
      assert.equal(msg(bad), null, JSON.stringify(bad));
    }
    assert.equal(parseStageMessage(new TextEncoder().encode('{nope'), ORIGIN), null);
  });

  it('accepts only same-origin http(s) URLs', () => {
    assert.equal(sameOriginUrl('/s/1.png', ORIGIN), `${ORIGIN}/s/1.png`);
    assert.equal(sameOriginUrl(`${ORIGIN}/s/1.png`, ORIGIN), `${ORIGIN}/s/1.png`);
    assert.equal(sameOriginUrl('data:image/png;base64,AA', ORIGIN), null);
    assert.equal(sameOriginUrl('/s/1.png', 'not a url'), null);
  });
});

describe('stage state', () => {
  it('starts connecting with captions as configured and a default persona', () => {
    const state = initialState(true);
    assert.equal(state.status, 'Connecting...');
    assert.equal(state.captionsEnabled, true);
    assert.equal(state.personaName, DEFAULT_PERSONA_NAME);
    assert.equal(state.presence, 'active');
    assert.equal(state.slide, null);
    assert.equal(initialState(false).captionsEnabled, false);
  });

  it('applies agent messages and events without mutating the previous state', () => {
    const start = initialState(true);
    let state = reduce(start, { type: 'message', message: { kind: 'presence', state: 'paused' } });
    assert.equal(state.presence, 'paused');
    assert.equal(start.presence, 'active');
    const slide = { kind: 'slide', deckId: 'd', index: 0, url: '/a', count: 3, nextUrl: '/b' } as const;
    state = reduce(state, { type: 'message', message: slide });
    assert.deepEqual(state.slide, { deckId: 'd', index: 0, url: '/a', count: 3, nextUrl: '/b' });
    state = reduce(state, { type: 'message', message: { kind: 'product' } });
    assert.equal(state.slide, null);
    state = reduce(state, { type: 'speaking', speaking: true });
    assert.equal(state.speaking, true);
    state = reduce(state, { type: 'status', text: '' });
    assert.equal(state.status, '');
    state = reduce(state, { type: 'caption', caption: { id: 'a', speaker: 'Eva', text: 'Hi', final: true } });
    assert.deepEqual(state.captions.map((c) => c.text), ['Hi']);
  });

  it('uses the participant name only until the agent sends a persona', () => {
    let state = reduce(initialState(true), { type: 'agent_name', name: ' Eva ' });
    assert.equal(state.personaName, 'Eva');
    assert.equal(reduce(state, { type: 'agent_name', name: '  ' }), state);
    state = reduce(state, { type: 'message', message: { kind: 'persona', name: 'Maya' } });
    assert.equal(state.personaName, 'Maya');
    assert.equal(reduce(state, { type: 'agent_name', name: 'agent-bot' }).personaName, 'Maya');
  });

  it('formats the paused pill and avatar letter', () => {
    assert.equal(pausedText('Eva'), "Paused - say 'Eva, resume'");
    assert.equal(avatarInitial(' eva'), 'E');
    assert.equal(avatarInitial(''), '?');
  });
});
