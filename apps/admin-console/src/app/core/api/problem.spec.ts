import { HttpErrorResponse } from '@angular/common/http';
import { problemMessages, toProblem } from './problem';

describe('toProblem', () => {
  it('reads RFC 9457 problem details with field errors', () => {
    const error = new HttpErrorResponse({
      status: 400,
      error: {
        type: 'https://errors.demoagent.dev/validation_failed',
        title: 'Map cannot be published',
        status: 400,
        detail: null,
        errors: { 'features[0].page_keys': ['Unknown page_key: x.'], pages: 'single' },
      },
    });
    const problem = toProblem(error);
    expect(problem.title).toBe('Map cannot be published');
    expect(problem.errors).toEqual({ 'features[0].page_keys': ['Unknown page_key: x.'], pages: ['single'] });
    expect(problemMessages(problem)).toEqual([
      'Map cannot be published',
      'features[0].page_keys: Unknown page_key: x.',
      'pages: single',
    ]);
  });

  it('describes an unreachable API', () => {
    const problem = toProblem(new HttpErrorResponse({ status: 0 }));
    expect(problem.title).toBe('The API cannot be reached');
  });

  it('falls back to the HTTP status for non-problem bodies', () => {
    const problem = toProblem(new HttpErrorResponse({ status: 502, error: 'Bad gateway' }));
    expect(problem.title).toBe('Request failed (502)');
    expect(problem.errors).toBeNull();
  });

  it('wraps plain errors and unknown values', () => {
    expect(toProblem(new Error('boom')).title).toBe('boom');
    expect(toProblem('x').title).toBe('Unexpected error');
  });

  it('joins title and detail', () => {
    const problem = toProblem(
      new HttpErrorResponse({ status: 409, error: { title: 'Conflict', detail: 'Reload.', status: 409 } }),
    );
    expect(problemMessages(problem)).toEqual(['Conflict: Reload.']);
  });
});
