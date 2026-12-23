import type { ErrorObject } from 'ajv';
import { MapRequest, ProductMap } from '../../core/api/api.models';
import schema from '../../core/api/map-request.schema.generated.json';
import { validate as precompiledValidator } from '../../core/api/map-request.validator.generated';

/** One problem in the editor, located by JSON path (`pages[0].page_key`) and, for syntax errors, by line. */
export interface MapIssue {
  path: string;
  message: string;
  line: number | null;
  /** `error` blocks saving; `publish` only blocks publishing (03-api.md 4.2 publish checks). */
  severity: 'error' | 'publish';
}

export interface MapValidation {
  value: MapRequest | null;
  issues: MapIssue[];
}

/** Server-side rules of Core.Api MapRequestValidator, mirrored so the editor shows them before a round trip. */
export const PAGE_KEY_PATTERN = /^[a-z0-9_]+(\.[a-z0-9_]+)*$/;
const MAX_ITEMS = 500;

/** The part of an Ajv validate function the editor uses: a type guard that leaves its errors on `errors`. */
interface ContractValidator {
  (data: unknown): boolean;
  errors?: ErrorObject[] | null;
}

/**
 * The contract validator, precompiled by `npm run contracts` (Ajv standalone code): compiling at runtime needs
 * `new Function`, which the console's CSP blocks (ADR 0045).
 */
function contractValidator(): ContractValidator {
  return precompiledValidator as ContractValidator;
}

/** Property names each object kind accepts, read from the generated contract schema. */
function knownProperties(def: 'MapRequest' | 'MapPageDto' | 'FeatureDto'): Set<string> {
  const defs = schema.$defs as Record<string, { properties?: Record<string, unknown> }>;
  return new Set(Object.keys(defs[def]?.properties ?? {}));
}

/** `/pages/0/page_key` -> `pages[0].page_key`. */
export function toPath(pointer: string): string {
  return pointer
    .split('/')
    .filter((part) => part !== '')
    .map((part) => part.replaceAll('~1', '/').replaceAll('~0', '~'))
    .reduce((path, part) => (/^\d+$/.test(part) ? `${path}[${part}]` : path ? `${path}.${part}` : part), '');
}

function ajvIssue(error: ErrorObject): MapIssue {
  const base = toPath(error.instancePath);
  if (error.keyword === 'required') {
    const param = (error.params as { missingProperty?: unknown }).missingProperty;
    const missing = typeof param === 'string' ? param : '';
    return { path: base ? `${base}.${missing}` : missing, message: 'is required', line: null, severity: 'error' };
  }
  return { path: base || '(root)', message: error.message ?? 'is invalid', line: null, severity: 'error' };
}

/**
 * Line (1-based) of a JSON.parse failure. V8 reports "line L column C", "position N", or (current versions) a quoted
 * excerpt around the bad token: `Unexpected token ',', ..."ges": [,]"... is not valid JSON`.
 */
export function syntaxErrorLine(text: string, message: string): number | null {
  const lineMatch = /line (\d+)/.exec(message);
  if (lineMatch?.[1]) return Number(lineMatch[1]);
  const posMatch = /position (\d+)/.exec(message);
  if (posMatch?.[1]) return lineAt(text, Number(posMatch[1]));
  const excerpt = /Unexpected token '(.)', (?:\.\.\.)?"([\s\S]*?)"(?:\.\.\.)? is not valid JSON/.exec(message);
  const token = excerpt?.[1];
  const snippet = excerpt?.[2];
  if (token === undefined || snippet === undefined) return null;
  const start = text.indexOf(snippet);
  return start < 0 ? null : lineAt(text, start + Math.max(0, snippet.indexOf(token)));
}

function lineAt(text: string, offset: number): number {
  return text.slice(0, offset).split('\n').length;
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function unknownKeys(value: unknown, def: 'MapRequest' | 'MapPageDto' | 'FeatureDto', path: string): MapIssue[] {
  if (!isObject(value)) return [];
  const known = knownProperties(def);
  return Object.keys(value)
    .filter((key) => !known.has(key))
    .map((key) => ({
      path: path ? `${path}.${key}` : key,
      message: 'is not a map field (it would be dropped on save)',
      line: null,
      severity: 'error' as const,
    }));
}

function strictnessIssues(value: unknown): MapIssue[] {
  if (!isObject(value)) return [];
  const pages = Array.isArray(value['pages']) ? value['pages'] : [];
  const features = Array.isArray(value['features']) ? value['features'] : [];
  return [
    ...unknownKeys(value, 'MapRequest', ''),
    ...pages.flatMap((p, i) => unknownKeys(p, 'MapPageDto', `pages[${i}]`)),
    ...features.flatMap((f, i) => unknownKeys(f, 'FeatureDto', `features[${i}]`)),
  ];
}

function issue(path: string, message: string, severity: MapIssue['severity'] = 'error'): MapIssue {
  return { path, message, line: null, severity };
}

/** Core.Api MapRequestValidator rules (lengths, page_key format and uniqueness, priority range). */
export function serverRuleIssues(map: MapRequest): MapIssue[] {
  const issues: MapIssue[] = [];
  if ((map.notes ?? '').length > 2000) issues.push(issue('notes', 'must be at most 2000 characters'));
  if (map.pages.length > MAX_ITEMS) issues.push(issue('pages', `must have at most ${MAX_ITEMS} pages`));
  if (map.features.length > MAX_ITEMS) issues.push(issue('features', `must have at most ${MAX_ITEMS} features`));
  const seen = new Set<string>();
  map.pages.forEach((page, i) => {
    const at = `pages[${i}]`;
    if (!PAGE_KEY_PATTERN.test(page.page_key) || page.page_key.length > 120) {
      issues.push(issue(`${at}.page_key`, 'must look like reports.sales (a-z, 0-9, _ and dots, max 120)'));
    }
    if (seen.has(page.page_key)) issues.push(issue(`${at}.page_key`, `duplicates page_key "${page.page_key}"`));
    seen.add(page.page_key);
    if (page.url_pattern.trim() === '') issues.push(issue(`${at}.url_pattern`, 'must not be empty'));
    if (page.title.trim() === '') issues.push(issue(`${at}.title`, 'must not be empty'));
    for (const key of ['reach_steps', 'key_elements'] as const) {
      const v = page[key];
      if (v !== null && !Array.isArray(v)) issues.push(issue(`${at}.${key}`, 'must be an array'));
    }
  });
  map.features.forEach((feature, i) => {
    const at = `features[${i}]`;
    if (feature.name.trim() === '') issues.push(issue(`${at}.name`, 'must not be empty'));
    if (feature.page_keys.length === 0) issues.push(issue(`${at}.page_keys`, 'must list at least one page_key'));
    if (feature.priority !== null && (feature.priority < 1 || feature.priority > 5)) {
      issues.push(issue(`${at}.priority`, 'must be 1-5'));
    }
  });
  return issues;
}

/** Publish checks (MapPublishRules): at least one page and every feature page_key exists. Playbooks are checked by the API. */
export function publishIssues(map: MapRequest): MapIssue[] {
  const keys = new Set(map.pages.map((p) => p.page_key));
  const issues: MapIssue[] = [];
  if (keys.size === 0) issues.push(issue('pages', 'a map needs at least one page to be published', 'publish'));
  map.features.forEach((feature, i) => {
    const missing = feature.page_keys.filter((k) => !keys.has(k));
    if (missing.length > 0) {
      issues.push(issue(`features[${i}].page_keys`, `unknown page_key: ${missing.join(', ')}`, 'publish'));
    }
  });
  return issues;
}

/** Parses and validates editor text against the contract schema, the server's rules and the publish checks. */
export function validateMapText(text: string): MapValidation {
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch (e: unknown) {
    const message = e instanceof Error ? e.message : 'Invalid JSON';
    return { value: null, issues: [{ path: '(json)', message, line: syntaxErrorLine(text, message), severity: 'error' }] };
  }
  const validate = contractValidator();
  const schemaIssues = validate(parsed) ? [] : (validate.errors ?? []).map(ajvIssue);
  const extra = strictnessIssues(parsed);
  if (schemaIssues.length > 0) return { value: null, issues: [...schemaIssues, ...extra] };
  const value = parsed as MapRequest;
  return { value, issues: [...extra, ...serverRuleIssues(value), ...publishIssues(value)] };
}

/** The editable part of a map (the import/export body), pretty-printed for the editor. */
export function toEditorText(map: ProductMap): string {
  const body: MapRequest = { notes: map.notes, pages: map.pages, features: map.features };
  return JSON.stringify(body, null, 2);
}

/** Maps server field errors (`features[0].page_keys`, `pages`) from a 400 problem into editor issues. */
export function problemToIssues(errors: Record<string, string[]> | null): MapIssue[] {
  return Object.entries(errors ?? {}).flatMap(([path, messages]) =>
    messages.map((message) => ({ path, message, line: null, severity: 'error' as const })),
  );
}
