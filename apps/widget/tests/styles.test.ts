import { describe, expect, it } from 'vitest';

import { APP_CSS } from '../src/app/styles.ts';

describe('APP_CSS', () => {
  it('lets the hidden attribute win over component display rules', () => {
    expect(APP_CSS).toMatch(/\[hidden\]\s*\{\s*display:\s*none\s*!important;?\s*\}/);
  });

  it('hides .rec and .lead elements that carry the hidden attribute', () => {
    const host = document.createElement('div');
    document.body.append(host);
    const root = host.attachShadow({ mode: 'open' });
    root.innerHTML = `<style>${APP_CSS}</style><span class="rec" hidden></span><form class="lead" hidden></form><span class="rec"></span>`;
    const [rec, lead, shown] = [...root.querySelectorAll<HTMLElement>('.rec, .lead')];
    expect(rec && getComputedStyle(rec).display).toBe('none');
    expect(lead && getComputedStyle(lead).display).toBe('none');
    expect(shown && getComputedStyle(shown).display).toBe('inline-block');
    host.remove();
  });
});
