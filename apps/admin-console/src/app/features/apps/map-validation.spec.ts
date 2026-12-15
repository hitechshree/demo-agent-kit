import { ProductMap } from '../../core/api/api.models';
import { problemToIssues, syntaxErrorLine, toEditorText, toPath, validateMapText } from './map-validation';

const page = {
  page_key: 'reports.sales',
  url_pattern: '/reports/sales',
  title: 'Sales report',
  purpose: 'Revenue by region',
  reach_steps: [],
  key_elements: null,
  screenshot_ref: null,
};
const feature = {
  name: 'Export',
  description: 'CSV export',
  talking_points: ['fast'],
  page_keys: ['reports.sales'],
  audiences: null,
  priority: 2,
};

function text(body: unknown): string {
  return JSON.stringify(body, null, 2);
}

describe('validateMapText', () => {
  it('accepts a valid map', () => {
    const result = validateMapText(text({ notes: null, pages: [page], features: [feature] }));
    expect(result.issues).toEqual([]);
    expect(result.value?.pages[0]?.page_key).toBe('reports.sales');
  });

  it('reports JSON syntax errors with a line', () => {
    const result = validateMapText('{\n  "notes": null,\n  "pages": [,]\n}');
    expect(result.value).toBeNull();
    expect(result.issues[0]?.path).toBe('(json)');
    expect(result.issues[0]?.line).toBe(3);
  });

  it('reports contract schema errors by path', () => {
    const result = validateMapText(text({ notes: 1, pages: [{ ...page, title: 5 }], features: [] }));
    const paths = result.issues.map((i) => i.path);
    expect(paths).toContain('notes');
    expect(paths).toContain('pages[0].title');
    expect(validateMapText(text({ pages: [] })).issues.map((i) => `${i.path} ${i.message}`)).toEqual(
      expect.arrayContaining(['notes is required', 'features is required']),
    );
  });

  it('flags unknown properties, which the API would silently drop', () => {
    const result = validateMapText(text({ notes: null, pages: [{ ...page, pagekey: 'x' }], features: [], extra: 1 }));
    expect(result.issues.map((i) => i.path)).toEqual(expect.arrayContaining(['extra', 'pages[0].pagekey']));
  });

  it('applies the server rules', () => {
    const result = validateMapText(
      text({
        notes: 'x'.repeat(2001),
        pages: [
          { ...page, page_key: 'Bad Key', reach_steps: {} },
          { ...page, page_key: 'Bad Key', url_pattern: ' ', title: '' },
        ],
        features: [{ ...feature, name: ' ', page_keys: [], priority: 9 }],
      }),
    );
    const messages = result.issues.filter((i) => i.severity === 'error').map((i) => i.path);
    expect(messages).toEqual(
      expect.arrayContaining([
        'notes',
        'pages[0].page_key',
        'pages[0].reach_steps',
        'pages[1].page_key',
        'pages[1].url_pattern',
        'pages[1].title',
        'features[0].name',
        'features[0].page_keys',
        'features[0].priority',
      ]),
    );
  });

  it('separates publish blockers from save errors', () => {
    const result = validateMapText(text({ notes: null, pages: [], features: [{ ...feature, page_keys: ['missing'] }] }));
    expect(result.issues.every((i) => i.severity === 'publish')).toBe(true);
    expect(result.issues.map((i) => i.path)).toEqual(['pages', 'features[0].page_keys']);
  });
});

describe('map-validation helpers', () => {
  it('converts JSON pointers to paths', () => {
    expect(toPath('/pages/0/page_key')).toBe('pages[0].page_key');
    expect(toPath('')).toBe('');
    expect(toPath('/a~1b/c~0d')).toBe('a/b.c~d');
  });

  it('finds the line of a parse error from either message form', () => {
    expect(syntaxErrorLine('{\n\nx', 'Unexpected token (line 3 column 1)')).toBe(3);
    expect(syntaxErrorLine('{\n\nx', 'Unexpected token x in JSON at position 3')).toBe(3);
    expect(syntaxErrorLine('x', 'nothing')).toBeNull();
  });

  it('keeps only the editable part of a map', () => {
    const map: ProductMap = {
      id: 'm',
      app_id: 'a',
      version: 1,
      status: 'draft',
      source: 'manual',
      created_at: '',
      published_at: null,
      forbidden_rules: [],
      notes: 'n',
      pages: [page],
      features: [],
    };
    expect(JSON.parse(toEditorText(map))).toEqual({ notes: 'n', pages: [page], features: [] });
  });

  it('turns server field errors into issues', () => {
    expect(problemToIssues({ pages: ['A map needs at least one page.'] })).toEqual([
      { path: 'pages', message: 'A map needs at least one page.', line: null, severity: 'error' },
    ]);
    expect(problemToIssues(null)).toEqual([]);
  });
});

describe('syntaxErrorLine with excerpt messages', () => {
  it('locates the token from a quoted excerpt', () => {
    const text = '{\n  "a": 1,\n  "b": [,]\n}';
    expect(syntaxErrorLine(text, 'Unexpected token \',\', ..."  "b": [,]\n}" is not valid JSON')).toBe(3);
    expect(syntaxErrorLine(text, 'Unexpected token \'x\', "zzz" is not valid JSON')).toBeNull();
  });
});
