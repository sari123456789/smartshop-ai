import { HttpErrorResponse } from '@angular/common/http';
import { errorBody } from '../../testing/fixtures';
import { classifyError, isAmbiguous } from './error-messages';

const httpError = (status: number, body: unknown = null) => new HttpErrorResponse({ status, error: body });

describe('classifyError', () => {
  it.each([
    [409, 'session_conflict', 'session_conflict'],
    [404, 'session_not_found', 'session_expired'],
    [400, 'invalid_message', 'invalid_input'],
    [504, 'timeout', 'timeout'],
    [503, 'ai_unavailable', 'ai_unavailable'],
    [503, 'model_unavailable', 'model_unavailable'],
    [503, 'catalog_unavailable', 'catalog_unavailable'],
    [502, 'validation_failed', 'validation_failed'],
    [429, 'rate_limited', 'rate_limited'],
  ])('maps %i %s from the C# error contract', (status, code, kind) => {
    expect(classifyError(httpError(status, errorBody(code)))).toBe(kind);
  });

  it('falls back to HTTP status when the body is not a ChatResponse', () => {
    expect(classifyError(httpError(0))).toBe('backend_unavailable');
    expect(classifyError(httpError(400, { title: 'One or more validation errors occurred.' }))).toBe('invalid_input');
    expect(classifyError(httpError(500, 'boom'))).toBe('unexpected');
    expect(classifyError(new Error('x'))).toBe('unexpected');
  });

  it('treats only uncertain outcomes as ambiguous', () => {
    expect(isAmbiguous('timeout')).toBe(true);
    expect(isAmbiguous('backend_unavailable')).toBe(true);
    expect(isAmbiguous('session_conflict')).toBe(false);
    expect(isAmbiguous('invalid_input')).toBe(false);
    // The limiter rejects before the endpoint runs, so nothing was committed.
    expect(isAmbiguous('rate_limited')).toBe(false);
  });
});
