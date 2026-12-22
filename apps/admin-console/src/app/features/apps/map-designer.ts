import { Feature, ForbiddenRule, ForbiddenRuleRequest, JsonValue, MapPage, MapRequest } from '../../core/api/api.models';

/** An element worth pointing at on a page (`pages[].key_elements[]`, ADR 0021): ARIA role and accessible name. */
export interface KeyElement {
  role: string;
  name: string;
  note: string | null;
}

function isObject(value: JsonValue | undefined): value is Record<string, JsonValue> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** Reads `key_elements` leniently: entries without a string role and name are skipped. */
export function keyElements(page: MapPage): KeyElement[] {
  if (!Array.isArray(page.key_elements)) return [];
  return page.key_elements.flatMap((e) => {
    if (!isObject(e) || typeof e['role'] !== 'string' || typeof e['name'] !== 'string') return [];
    const note = e['note'];
    return [{ role: e['role'], name: e['name'], note: typeof note === 'string' ? note : null }];
  });
}

export function escapeRegex(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/** The forbidden rule that never presses exactly this element (role + exact accessible name). */
export function neverPressRule(element: KeyElement, reason: string): ForbiddenRuleRequest {
  return { kind: 'element', pattern: { role: element.role, name_regex: `^${escapeRegex(element.name)}$` }, reason, enabled: null };
}

/** True when an enabled element rule matches the element (role must match if the rule names one). */
export function isNeverPress(element: KeyElement, rules: ForbiddenRule[]): boolean {
  return rules.some((rule) => {
    if (!rule.enabled || rule.kind !== 'element' || !isObject(rule.pattern)) return false;
    const role = rule.pattern['role'];
    const nameRegex = rule.pattern['name_regex'];
    if (typeof role === 'string' && role !== element.role) return false;
    if (typeof nameRegex !== 'string') return typeof role === 'string' && rule.pattern['testid'] === undefined;
    try {
      return new RegExp(nameRegex).test(element.name);
    } catch {
      return false;
    }
  });
}

export function newPage(existing: MapPage[]): MapPage {
  let n = existing.length + 1;
  while (existing.some((p) => p.page_key === `page_${n}`)) n++;
  return { page_key: `page_${n}`, url_pattern: '/', title: `Page ${n}`, purpose: '', reach_steps: [], key_elements: [], screenshot_ref: null };
}

export function newFeature(pageKey: string, existing: Feature[]): Feature {
  let n = existing.length + 1;
  while (existing.some((f) => f.name === `New feature ${n}`)) n++;
  return { name: `New feature ${n}`, description: '', talking_points: [], page_keys: [pageKey], audiences: null, priority: 3 };
}

/** Renames a page and every feature reference to it. */
export function renamePageKey(map: MapRequest, from: string, to: string): MapRequest {
  return {
    ...map,
    pages: map.pages.map((p) => (p.page_key === from ? { ...p, page_key: to } : p)),
    features: map.features.map((f) => ({ ...f, page_keys: f.page_keys.map((k) => (k === from ? to : k)) })),
  };
}

/** Removes a page and drops it from features; a feature left with no page is removed too. */
export function removePage(map: MapRequest, key: string): MapRequest {
  return {
    ...map,
    pages: map.pages.filter((p) => p.page_key !== key),
    features: map.features
      .map((f) => ({ ...f, page_keys: f.page_keys.filter((k) => k !== key) }))
      .filter((f) => f.page_keys.length > 0),
  };
}

export interface MapDiff {
  pagesAdded: string[];
  pagesRemoved: string[];
  pagesChanged: string[];
  featuresAdded: string[];
  featuresRemoved: string[];
  featuresChanged: string[];
}

function same(a: unknown, b: unknown): boolean {
  return JSON.stringify(a) === JSON.stringify(b);
}

function diffBy<T>(next: T[], base: T[], key: (item: T) => string): { added: string[]; removed: string[]; changed: string[] } {
  const before = new Map(base.map((i) => [key(i), i]));
  const after = new Map(next.map((i) => [key(i), i]));
  return {
    added: [...after.keys()].filter((k) => !before.has(k)),
    removed: [...before.keys()].filter((k) => !after.has(k)),
    changed: [...after.entries()].filter(([k, v]) => before.has(k) && !same(v, before.get(k))).map(([k]) => k),
  };
}

/** What `next` changes relative to `base` (the published version), by page key and feature name. */
export function mapDiff(next: MapRequest, base: MapRequest): MapDiff {
  const pages = diffBy(next.pages, base.pages, (p) => p.page_key);
  const features = diffBy(next.features, base.features, (f) => f.name);
  return {
    pagesAdded: pages.added,
    pagesRemoved: pages.removed,
    pagesChanged: pages.changed,
    featuresAdded: features.added,
    featuresRemoved: features.removed,
    featuresChanged: features.changed,
  };
}

export function diffCount(diff: MapDiff): number {
  const lists: string[][] = [
    diff.pagesAdded,
    diff.pagesRemoved,
    diff.pagesChanged,
    diff.featuresAdded,
    diff.featuresRemoved,
    diff.featuresChanged,
  ];
  return lists.reduce((sum, list) => sum + list.length, 0);
}
