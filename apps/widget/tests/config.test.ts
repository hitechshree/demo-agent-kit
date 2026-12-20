import { describe, expect, it } from 'vitest';

import { cleanPrefill, configProblems, DEFAULT_LABEL, parseConfig, safeUrl, wantsOpen } from '../src/shared/config.ts';
import { APP, KEY, SCRIPT } from './helpers.ts';

describe('parseConfig', () => {
  it('reads the documented data attributes', () => {
    const config = parseConfig(
      { key: KEY, app: APP.toUpperCase(), position: 'bottom-left', label: 'Try it', language: 'hi', theme: 'dark',
        languages: 'en, hi, xx-INVALID!, auto, en', product: 'Acme CRM', bookingUrl: 'https://book.example.test/x' },
      SCRIPT,
    );
    expect(config).toMatchObject({
      key: KEY, appId: APP, position: 'bottom-left', label: 'Try it', language: 'hi', theme: 'dark',
      languages: ['en', 'hi'], product: 'Acme CRM', bookingUrl: 'https://book.example.test/x', mode: 'modal',
      apiBase: 'https://cdn.example.test', appUrl: 'https://cdn.example.test/widget/v1/widget-app.js',
      meetingJoin: false,
    });
    expect(parseConfig({ key: KEY, app: APP, meetingJoin: 'true' }, SCRIPT).meetingJoin).toBe(true);
    expect(parseConfig({ key: KEY, app: APP, meetingJoin: 'yes' }, SCRIPT).meetingJoin).toBe(false);
  });

  it('falls back to safe defaults for missing or malformed values', () => {
    const config = parseConfig(
      { key: 'sk_live_secret', app: 'not-a-uuid', position: 'top', theme: 'neon', language: '<b>', label: '  ',
        bookingUrl: 'javascript:alert(1)', api: 'ftp://x' },
      SCRIPT,
    );
    expect(config).toMatchObject({
      key: '', appId: '', position: 'bottom-right', theme: 'auto', language: 'auto', label: DEFAULT_LABEL,
      bookingUrl: '', apiBase: '', product: 'the product',
    });
    expect(configProblems(config)).toContain('data-key and data-app are required');
    expect(configProblems(config)).toContain('api origin unknown');
  });

  it('accepts the link page attributes and a data-api override', () => {
    const config = parseConfig({ mode: 'fullscreen', open: 'true', linkToken: 'abcDEF123_-x', api: 'https://api.example.test/v1' }, SCRIPT);
    expect(config).toMatchObject({ mode: 'fullscreen', openOnLoad: true, linkToken: 'abcDEF123_-x', apiBase: 'https://api.example.test' });
    expect(configProblems(config)).toEqual([]);
  });

  it('reports a missing script URL', () => {
    expect(configProblems(parseConfig({ key: KEY, app: APP }, ''))).toEqual(['api origin unknown', 'script URL unknown']);
  });
});

describe('helpers', () => {
  it('safeUrl allows https and local http only', () => {
    expect(safeUrl('https://a.test/x')).toBe('https://a.test/x');
    expect(safeUrl('http://localhost:3000/')).toBe('http://localhost:3000/');
    expect(safeUrl('http://evil.test/')).toBe('');
    expect(safeUrl('data:text/html,x')).toBe('');
    expect(safeUrl('not a url')).toBe('');
    expect(safeUrl(undefined)).toBe('');
  });

  it('wantsOpen matches ?demo=open only', () => {
    expect(wantsOpen('?demo=open')).toBe(true);
    expect(wantsOpen('?x=1&demo=open')).toBe(true);
    expect(wantsOpen('?demo=1')).toBe(false);
  });

  it('cleanPrefill keeps short strings and valid emails', () => {
    expect(cleanPrefill({ name: ' Priya ', email: 'priya@acme.test', company: 'Acme', role: 'x' })).toEqual({
      name: 'Priya', email: 'priya@acme.test', company: 'Acme',
    });
    expect(cleanPrefill({ name: 5, email: 'nope', company: '' })).toEqual({});
    expect(cleanPrefill(null)).toEqual({});
    expect(cleanPrefill({ name: 'x'.repeat(500) }).name).toHaveLength(120);
  });
});
