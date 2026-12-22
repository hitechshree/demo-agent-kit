import { AuditEntry, JsonValue } from '../../core/api/api.models';
import { csvField } from '../sessions/csv';

export interface FieldChange {
  field: string;
  before: string;
  after: string;
}

function show(value: JsonValue | undefined): string {
  if (value === undefined || value === null) return '';
  return typeof value === 'string' ? value : JSON.stringify(value);
}

function asObject(value: JsonValue): Record<string, JsonValue> | null {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? value : null;
}

/** Field-level before/after diff of an audit entry; non-object values compare as one `value` field. */
export function auditChanges(entry: Pick<AuditEntry, 'before' | 'after'>): FieldChange[] {
  const before = asObject(entry.before);
  const after = asObject(entry.after);
  if (before === null && after === null) {
    const change = { field: 'value', before: show(entry.before), after: show(entry.after) };
    return change.before === change.after ? [] : [change];
  }
  const keys = [...new Set([...Object.keys(before ?? {}), ...Object.keys(after ?? {})])].sort();
  return keys
    .map((field) => ({ field, before: show(before?.[field]), after: show(after?.[field]) }))
    .filter((c) => c.before !== c.after);
}

export function actorLabel(entry: AuditEntry): string {
  return entry.actor ? `${entry.actor.display_name} <${entry.actor.email}>` : 'system';
}

const HEADER = ['at', 'actor', 'action', 'entity_type', 'entity_id', 'changes'];

/** Audit rows as CSV (formula-safe, like the sessions export). */
export function auditToCsv(rows: readonly AuditEntry[]): string {
  const lines = rows.map((e) =>
    [e.at, actorLabel(e), e.action, e.entity_type, e.entity_id, auditChanges(e).map((c) => `${c.field}: ${c.before} -> ${c.after}`).join('; ')]
      .map(csvField)
      .join(','),
  );
  return [HEADER.join(','), ...lines].join('\r\n') + '\r\n';
}
