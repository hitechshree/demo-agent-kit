import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuditEntry } from '../../core/api/api.models';
import { actorLabel, auditChanges, auditToCsv } from './audit.model';
import { AuditPage } from './audit.page';

const entry = (overrides: Partial<AuditEntry> = {}): AuditEntry => ({
  id: 'e1',
  at: '2026-12-01T10:00:00Z',
  action: 'forbidden_rule.update',
  entity_type: 'forbidden_rule',
  entity_id: 'r1',
  actor: { id: 'u1', email: 'admin@local.test', display_name: 'Admin' },
  before: { reason: 'old', enabled: true, kind: 'element' },
  after: { reason: 'new', enabled: true, kind: 'element' },
  ...overrides,
});

describe('audit model', () => {
  it('diffs before and after by field', () => {
    expect(auditChanges(entry())).toEqual([{ field: 'reason', before: 'old', after: 'new' }]);
    expect(auditChanges(entry({ before: null, after: { n: 1 } }))).toEqual([{ field: 'n', before: '', after: '1' }]);
    expect(auditChanges(entry({ before: null, after: null }))).toEqual([]);
    expect(auditChanges(entry({ before: null, after: 'x' }))).toEqual([{ field: 'value', before: '', after: 'x' }]);
  });

  it('labels actors and exports formula-safe CSV', () => {
    expect(actorLabel(entry())).toBe('Admin <admin@local.test>');
    expect(actorLabel(entry({ actor: null }))).toBe('system');
    const csv = auditToCsv([
      entry({ action: '=cmd|calc', actor: { id: 'u1', email: 'a@local.test', display_name: 'A' }, after: { reason: 'x' }, before: null }),
    ]);
    expect(csv.split('\r\n')[0]).toBe('at,actor,action,entity_type,entity_id,changes');
    expect(csv).toContain(",'=cmd|calc,");
    expect(csv).toContain('reason:  -> x');
  });
});

describe('AuditPage', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    vi.restoreAllMocks();
  });

  it('lists entries with diffs, pages, filters and exports', async () => {
    const fixture = TestBed.createComponent(AuditPage);
    fixture.detectChanges();
    http.expectOne('/v1/audit-log?limit=50').flush({ items: [entry()], next_cursor: 'c1' });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="audit-entries"]')?.textContent).toContain('forbidden_rule.update');
    expect(el.querySelector('.before')?.textContent).toBe('old');

    el.querySelector<HTMLButtonElement>('[data-testid="audit-more"]')?.click();
    http.expectOne('/v1/audit-log?limit=50&cursor=c1').flush({ items: [entry({ id: 'e2', action: 'map.publish' })], next_cursor: null });
    await fixture.whenStable();
    expect(el.querySelectorAll('[data-testid="audit-entries"] > li')).toHaveLength(2);
    expect(el.querySelector('[data-testid="audit-more"]')).toBeNull();

    const action = el.querySelector<HTMLInputElement>('[data-testid="audit-action"]');
    if (!action) throw new Error('filter missing');
    action.value = 'map.';
    action.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    el.querySelector('form')?.dispatchEvent(new Event('submit'));
    http.expectOne('/v1/audit-log?limit=50&action=map.').flush({ items: [], next_cursor: null });
    await fixture.whenStable();
    expect(el.textContent).toContain('No audit entries match.');
  });

  it('exports the loaded rows and shows errors', async () => {
    const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:x');
    vi.spyOn(URL, 'revokeObjectURL').mockReturnValue(undefined);
    const fixture = TestBed.createComponent(AuditPage);
    fixture.detectChanges();
    http.expectOne('/v1/audit-log?limit=50').flush({ items: [entry()], next_cursor: null });
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    el.querySelector<HTMLButtonElement>('[data-testid="audit-export"]')?.click();
    expect(createUrl).toHaveBeenCalled();

    const failing = TestBed.createComponent(AuditPage);
    failing.detectChanges();
    http.expectOne('/v1/audit-log?limit=50').flush({ title: 'Forbidden', status: 403 }, { status: 403, statusText: 'Forbidden' });
    await failing.whenStable();
    expect((failing.nativeElement as HTMLElement).textContent).toContain('Forbidden');
  });
});
