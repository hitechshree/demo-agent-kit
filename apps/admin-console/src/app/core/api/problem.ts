import { HttpErrorResponse } from '@angular/common/http';

/** RFC 9457 problem details as returned by Core.Api (03-api.md section 3). */
export interface Problem {
  type: string;
  title: string;
  status: number;
  detail: string | null;
  errors: Record<string, string[]> | null;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function toErrors(value: unknown): Record<string, string[]> | null {
  if (!isRecord(value)) return null;
  const out: Record<string, string[]> = {};
  for (const [key, messages] of Object.entries(value)) {
    out[key] = Array.isArray(messages) ? messages.map((m) => String(m)) : [String(messages)];
  }
  return out;
}

/** Turns any HTTP failure into a Problem the UI can show. */
export function toProblem(error: unknown): Problem {
  if (error instanceof HttpErrorResponse) {
    const body: unknown = error.error;
    if (isRecord(body) && typeof body['title'] === 'string') {
      return {
        type: typeof body['type'] === 'string' ? body['type'] : 'about:blank',
        title: body['title'],
        status: typeof body['status'] === 'number' ? body['status'] : error.status,
        detail: typeof body['detail'] === 'string' ? body['detail'] : null,
        errors: toErrors(body['errors']),
      };
    }
    return {
      type: 'about:blank',
      title: error.status === 0 ? 'The API cannot be reached' : `Request failed (${error.status})`,
      status: error.status,
      detail: null,
      errors: null,
    };
  }
  return {
    type: 'about:blank',
    title: error instanceof Error ? error.message : 'Unexpected error',
    status: 0,
    detail: null,
    errors: null,
  };
}

/** One line per problem, field errors first: suitable for a snackbar or an inline list. */
export function problemMessages(problem: Problem): string[] {
  const fieldMessages = Object.entries(problem.errors ?? {}).flatMap(([field, messages]) =>
    messages.map((m) => `${field}: ${m}`),
  );
  const head = problem.detail ? `${problem.title}: ${problem.detail}` : problem.title;
  return [head, ...fieldMessages];
}
