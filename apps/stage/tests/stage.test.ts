import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import {
  addCaption,
  CAPTION_LINES,
  CaptionIds,
  livekitOrigin,
  MAX_CAPTION_CHARS,
  DEFAULT_LIVEKIT_URL,
  parseCaptionMessage,
  parseConfig,
  shouldPlayAudio,
  stageReadyMessage,
  urlWithoutToken,
  type Caption,
} from '../src/stage.ts';

const TOKEN = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJzdGFnZSJ9.c2lnbmF0dXJl';
const enc = (v: unknown): Uint8Array => new TextEncoder().encode(JSON.stringify(v));
const cap = (id: string, text: string, final = true): Caption => ({ id, speaker: 'Eva', text, final });

describe('parseConfig', () => {
  it('reads the token and defaults', () => {
    assert.deepEqual(parseConfig(`?t=${TOKEN}`, undefined), {
      token: TOKEN,
      livekitUrl: DEFAULT_LIVEKIT_URL,
      captions: true,
    });
    assert.equal(parseConfig(`?t=${TOKEN}&captions=off`, 'wss://lk.example.test').captions, false);
    assert.equal(parseConfig(`?t=${TOKEN}`, 'wss://lk.example.test').livekitUrl, 'wss://lk.example.test');
  });

  it('rejects a missing or malformed token and non-websocket servers', () => {
    assert.throws(() => parseConfig('', undefined), /token/);
    assert.throws(() => parseConfig('?t=abc', undefined), /token/);
    assert.throws(() => parseConfig(`?t=${TOKEN}"><script>`, undefined), /token/);
    assert.throws(() => parseConfig(`?t=${TOKEN}`, 'https://evil.test'), /ws/);
  });

  it('ignores a server URL in the query string', () => {
    assert.equal(parseConfig(`?t=${TOKEN}&lk=wss://evil.test`, undefined).livekitUrl, DEFAULT_LIVEKIT_URL);
  });
});

describe('captions', () => {
  it('keeps the last two lines and updates a segment in place', () => {
    let lines = addCaption([], cap('a', 'Hello', false));
    lines = addCaption(lines, cap('a', 'Hello there'));
    assert.deepEqual(lines.map((l) => l.text), ['Hello there']);
    lines = addCaption(lines, cap('b', 'Second'));
    lines = addCaption(lines, cap('c', '  Third  '));
    assert.equal(lines.length, CAPTION_LINES);
    assert.deepEqual(lines.map((l) => l.text), ['Second', 'Third']);
    assert.equal(addCaption(lines, cap('d', '   ')), lines);
  });

  it('parses caption messages defensively', () => {
    assert.deepEqual(parseCaptionMessage(enc({ speaker: 'Eva', text: 'Hi', final: false }), 'x'), {
      id: 'x',
      speaker: 'Eva',
      text: 'Hi',
      final: false,
    });
    assert.equal(parseCaptionMessage(enc({ speaker: 'Eva', text: 'Hi', id: 'seg1' }), 'x')?.id, 'seg1');
    assert.equal(parseCaptionMessage(enc({ speaker: 'Eva', text: 'a'.repeat(900) }), 'x')?.text.length, 500);
    assert.equal(parseCaptionMessage(enc({ text: 'no speaker' }), 'x'), null);
    assert.equal(parseCaptionMessage(enc('just a string'), 'x'), null);
    assert.equal(parseCaptionMessage(enc(null), 'x'), null);
    assert.equal(parseCaptionMessage(new TextEncoder().encode('{not json'), 'x'), null);
  });
});

describe('room rules', () => {
  it('reports the first-frame time and plays only agent audio', () => {
    assert.deepEqual(JSON.parse(new TextDecoder().decode(stageReadyMessage(1530.4, 100))), {
      type: 'stage_ready',
      first_frame_ms: 1430,
    });
    assert.equal(shouldPlayAudio(true, 'audio'), true);
    assert.equal(shouldPlayAudio(false, 'audio'), false);
    assert.equal(shouldPlayAudio(true, 'video'), false);
  });
});

describe('helpers for the page', () => {
  it('removes the token from the URL', () => {
    assert.equal(urlWithoutToken(`https://x.test/stage/s1?t=${TOKEN}&captions=off#a`), '/stage/s1?captions=off#a');
    assert.equal(urlWithoutToken(`https://x.test/stage/s1?t=${TOKEN}`), '/stage/s1');
  });

  it('derives the CSP websocket origin from the build URL only', () => {
    assert.equal(livekitOrigin(undefined), 'ws://127.0.0.1:7880');
    assert.equal(livekitOrigin('wss://lk.example.test/rtc?x=1'), 'wss://lk.example.test');
    assert.throws(() => livekitOrigin('https://lk.example.test'), /ws/);
  });

  it('keeps partial captions on one line until a final one', () => {
    const ids = new CaptionIds();
    assert.equal(ids.next('agent', false), 'agent-0');
    assert.equal(ids.next('agent', true), 'agent-0');
    assert.equal(ids.next('agent', false), 'agent-1');
    assert.equal(ids.next('other', false), 'other-0');
  });

  it('caps caption length', () => {
    const lines = addCaption([], cap('a', 'x'.repeat(MAX_CAPTION_CHARS + 50)));
    assert.equal(lines[0]?.text.length, MAX_CAPTION_CHARS);
  });
});
