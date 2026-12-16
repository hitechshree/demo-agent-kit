import { SessionSummary } from '../../core/api/api.models';

const HEADER = ['started', 'visitor', 'company', 'channel', 'language', 'duration_s', 'lead_score', 'end_reason', 'status'];

/** RFC 4180 field quoting; a leading = + - @ is prefixed with ' so spreadsheets do not run it as a formula. */
export function csvField(value: string | number | null | undefined): string {
  if (value === null || value === undefined) return '';
  let text = String(value);
  if (/^[=+\-@\t\r]/.test(text)) text = `'${text}`;
  return /[",\r\n]/.test(text) ? `"${text.replaceAll('"', '""')}"` : text;
}

/** Sessions list as CSV. Emails are left out on purpose: the export is for reporting, not contact data. */
export function sessionsToCsv(rows: readonly SessionSummary[]): string {
  const lines = rows.map((s) =>
    [
      s.started_at ?? s.requested_at,
      s.visitor?.name,
      s.visitor?.company,
      s.channel,
      s.language,
      s.duration_s,
      s.lead_score,
      s.end_reason,
      s.status,
    ]
      .map(csvField)
      .join(','),
  );
  return [HEADER.join(','), ...lines].join('\r\n') + '\r\n';
}
