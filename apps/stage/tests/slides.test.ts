// Slide mode extras (task 2.4, ADR 0032): deck size counter and next-slide preload on the `stage` topic.
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import { MAX_SLIDES, parseStageMessage } from '../src/stage.ts';
import { initialState, reduce, slideCounterText } from '../src/state.ts';

const ORIGIN = 'https://demo.example.test';
const enc = (v: unknown): Uint8Array => new TextEncoder().encode(JSON.stringify(v));
const msg = (v: unknown) => parseStageMessage(enc(v), ORIGIN);
const base = { type: 'slide', deck_id: 'd1', slide_index: 2, url: '/v1/slides/t2' };

describe('slide messages from present_slides', () => {
  it('reads slide_count and a same-origin next_url', () => {
    assert.deepEqual(msg({ ...base, slide_count: 5, next_url: '/v1/slides/t3' }), {
      kind: 'slide',
      deckId: 'd1',
      index: 2,
      url: `${ORIGIN}/v1/slides/t2`,
      count: 5,
      nextUrl: `${ORIGIN}/v1/slides/t3`,
    });
  });

  it('drops bad extras but keeps the slide', () => {
    for (const extras of [
      { slide_count: 2 }, // not more than the index
      { slide_count: 2.5 },
      { slide_count: '5' },
      { slide_count: MAX_SLIDES + 1 },
      { next_url: 'https://evil.test/x.png' },
      { next_url: 42 },
    ]) {
      const parsed = msg({ ...base, ...extras });
      assert.equal(parsed?.kind, 'slide', JSON.stringify(extras));
      if (parsed?.kind === 'slide') {
        assert.equal(parsed.url, `${ORIGIN}/v1/slides/t2`);
        assert.equal(parsed.count, null);
        assert.equal(parsed.nextUrl, null);
      }
    }
  });

  it('a product message after slides returns to the product', () => {
    let state = initialState(true);
    const slide = msg({ ...base, slide_count: 5 });
    assert.ok(slide);
    state = reduce(state, { type: 'message', message: slide });
    assert.equal(slideCounterText(state.slide), '3 / 5');
    const back = msg({ type: 'slide', deck_id: 'd1', slide_index: -1 });
    assert.ok(back);
    state = reduce(state, { type: 'message', message: back });
    assert.equal(state.slide, null);
    assert.equal(slideCounterText(state.slide), '');
  });

  it('shows no counter when the deck size is unknown', () => {
    assert.equal(slideCounterText({ deckId: 'd', index: 0, url: '/a', count: null, nextUrl: null }), '');
    assert.equal(slideCounterText({ deckId: 'd', index: 11, url: '/a', count: 12, nextUrl: null }), '12 / 12');
  });
});
