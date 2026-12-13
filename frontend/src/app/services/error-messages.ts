import { HttpErrorResponse } from '@angular/common/http';

export type ErrorKind =
  | 'backend_unavailable'
  | 'ai_unavailable'
  | 'model_unavailable'
  | 'catalog_unavailable'
  | 'timeout'
  | 'invalid_input'
  | 'session_conflict'
  | 'session_expired'
  | 'rate_limited'
  | 'validation_failed'
  | 'unexpected';

/** Fixed Hebrew texts. Server exception details are never shown. */
export const ERROR_MESSAGES: Record<ErrorKind, string> = {
  backend_unavailable: 'לא ניתן להתחבר לשרת כרגע. בדקו את החיבור ונסו שוב.',
  ai_unavailable: 'שירות העוזר החכם אינו זמין כרגע. נסו שוב בעוד מספר דקות.',
  model_unavailable: 'מודל ה-AI אינו זמין כרגע. נסו שוב מאוחר יותר.',
  catalog_unavailable: 'קטלוג המוצרים אינו זמין כרגע. נסו שוב מאוחר יותר.',
  timeout: 'הבקשה ארכה זמן רב מדי. כדאי לבדוק את השיחה לפני ששולחים שוב.',
  invalid_input: 'לא ניתן לשלוח את ההודעה. ודאו שהיא אינה ריקה ואינה ארוכה מדי.',
  session_conflict: 'השיחה עודכנה במקביל (למשל בלשונית אחרת). רעננו את המצב ושלחו שוב אם צריך.',
  session_expired: 'השיחה פגה או שאינה זמינה עוד. ההודעה הבאה תפתח שיחה חדשה.',
  rate_limited: 'נשלחו יותר מדי בקשות בזמן קצר. המתינו כדקה ונסו שוב.',
  validation_failed: 'לא ניתן היה לאמת את התשובה מול הקטלוג, ולכן היא לא הוצגה. נסו לנסח מחדש.',
  unexpected: 'אירעה שגיאה לא צפויה. נסו שוב.',
};

/** Maps an HTTP failure from the C# API (ChatResponse.error.code or status) to a safe category. */
export function classifyError(error: unknown): ErrorKind {
  if (!(error instanceof HttpErrorResponse)) {
    return 'unexpected';
  }
  const code = readErrorCode(error.error);
  switch (code) {
    case 'session_conflict':
      return 'session_conflict';
    case 'session_not_found':
      return 'session_expired';
    case 'invalid_message':
      return 'invalid_input';
    case 'timeout':
      return 'timeout';
    case 'ai_unavailable':
      return 'ai_unavailable';
    case 'model_unavailable':
      return 'model_unavailable';
    case 'catalog_unavailable':
      return 'catalog_unavailable';
    case 'validation_failed':
    case 'limit_exceeded':
      return 'validation_failed';
  }
  switch (error.status) {
    case 0:
      return 'backend_unavailable';
    case 400:
      return 'invalid_input'; // ASP.NET model validation (ProblemDetails), e.g. message too long
    case 404:
      return 'session_expired';
    case 409:
      return 'session_conflict';
    case 429:
      return 'rate_limited';
    case 502:
    case 503:
      return 'ai_unavailable';
    case 504:
      return 'timeout';
    default:
      return 'unexpected';
  }
}

/** Outcomes where the server may or may not have committed the turn. */
export function isAmbiguous(kind: ErrorKind): boolean {
  return kind === 'timeout' || kind === 'backend_unavailable' || kind === 'unexpected';
}

function readErrorCode(body: unknown): string | null {
  if (typeof body !== 'object' || body === null) {
    return null;
  }
  const error = (body as Record<string, unknown>)['error'];
  if (typeof error !== 'object' || error === null) {
    return null;
  }
  const code = (error as Record<string, unknown>)['code'];
  return typeof code === 'string' ? code : null;
}

export function readAiMode(error: unknown): string | null {
  if (!(error instanceof HttpErrorResponse) || typeof error.error !== 'object' || error.error === null) {
    return null;
  }
  const mode = (error.error as Record<string, unknown>)['aiMode'];
  return typeof mode === 'string' && mode !== 'unknown' ? mode : null;
}
