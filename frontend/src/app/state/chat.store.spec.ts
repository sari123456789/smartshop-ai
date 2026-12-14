import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { EMPTY_FILTERS, chatResponse, errorBody, product } from '../../testing/fixtures';
import { SESSION_TOKEN_HEADER } from '../services/chat-api.service';
import { ERROR_MESSAGES } from '../services/error-messages';
import { SessionStorageService } from '../services/session-storage.service';
import { ChatStore } from './chat.store';

describe('ChatStore', () => {
  let store: ChatStore;
  let http: HttpTestingController;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    store = TestBed.inject(ChatStore);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function createSession(): void {
    http.expectOne('/api/sessions').flush({ sessionId: 's1', sessionToken: 'tok', expiresAt: '2026-12-13T00:00:00Z' });
  }

  function expectChat(): TestRequest {
    return http.expectOne('/api/chat');
  }

  it('creates a session lazily, stores it in sessionStorage and sends the token', () => {
    store.send('נעליים לבנות');
    expect(store.loading()).toBe(true);
    createSession();

    const request = expectChat();
    expect(request.request.headers.get(SESSION_TOKEN_HEADER)).toBe('tok');
    request.flush(chatResponse());

    expect(store.loading()).toBe(false);
    expect(TestBed.inject(SessionStorageService).load()).toEqual({ sessionId: 's1', token: 'tok' });
    expect(store.entries().map((entry) => entry.role)).toEqual(['user', 'assistant']);
    expect(store.entries()[1].products[0].name).toBe('Cedar High Top');
    expect(store.entries()[1].actionable).toBe(true);
  });

  it('keeps the pagination summary and asks for more through the normal chat flow', () => {
    store.send('נעליים');
    createSession();
    expectChat().flush(chatResponse({ resultSummary: { shown: 5, total: 12, hasMore: true }, messageSource: 'model' }));
    expect(store.entries()[1].summary).toEqual({ shown: 5, total: 12, hasMore: true });

    // "עוד" הוא הודעת שיחה רגילה - העימוד מנוהל ב-C#, לא בדפדפן.
    expect(store.requestMore()).toBe(true);
    expect(expectChat().request.body.message).toBe('תראה לי עוד');
  });

  it('prevents duplicate submissions while a request is pending', () => {
    expect(store.send('ראשון')).toBe(true);
    expect(store.send('שני')).toBe(false);
    createSession();
    expectChat().flush(chatResponse());
    expect(store.entries().filter((entry) => entry.role === 'user')).toHaveLength(1);
  });

  it('rejects empty and oversized messages without calling the API', () => {
    expect(store.send('   ')).toBe(false);
    expect(store.send('א'.repeat(1001))).toBe(false);
    expect(store.entries()).toEqual([]);
  });

  it('shows hard filters and soft preferences as separate chips', () => {
    store.send('נעליים נוחות להליכה');
    createSession();
    expectChat().flush(chatResponse({
      appliedFilters: { ...EMPTY_FILTERS, category: 'shoes', size: '38', maxPrice: 300 },
      appliedPreferences: { feature: 'נוחות להליכה' },
    }));

    expect(store.chips().filter((chip) => chip.kind === 'filter').map((chip) => chip.value)).toEqual(['shoes', '38', '₪300']);
    expect(store.chips().filter((chip) => chip.kind === 'preference')).toEqual([
      { key: 'preference.feature', label: 'תכונה', value: 'נוחות להליכה', kind: 'preference' },
    ]);
  });

  it('shows several categories or the whole catalog as one category chip', () => {
    store.filters.set({ ...EMPTY_FILTERS, categories: ['coats', 'shoes'] });
    expect(store.chips().find((chip) => chip.key === 'category')).toMatchObject({ label: 'קטגוריות', value: 'coats, shoes' });

    store.filters.set({ ...EMPTY_FILTERS, allCategories: true, color: 'black' });
    expect(store.chips().find((chip) => chip.key === 'category')?.value).toBe('כל הקטלוג');
  });

  it('labels chips with catalog names when lookups are available', () => {
    store.init();
    http.expectOne('/api/catalog/categories').flush([{ id: 1, nameHe: 'נעליים', slug: 'shoes' }]);
    http.expectOne('/api/catalog/colors').flush([{ id: 1, nameHe: 'לבן', slug: 'white', hexCode: '#FFFFFF' }]);
    store.filters.set({ ...EMPTY_FILTERS, category: 'shoes', color: 'white' });
    expect(store.chips().map((chip) => chip.value)).toEqual(['נעליים', 'לבן']);
  });

  it('marks only the newest result list as actionable', () => {
    store.send('א');
    createSession();
    expectChat().flush(chatResponse());
    store.send('ב');
    expectChat().flush(chatResponse({
      responseType: 'alternatives', products: [], alternatives: [product({ difference: 'מחיר גבוה ב-₪19 מהתקציב' })],
    }));

    const assistants = store.entries().filter((entry) => entry.role === 'assistant');
    expect(assistants.map((entry) => entry.actionable)).toEqual([false, true]);
    expect(assistants[1].alternatives).toHaveLength(1);
  });

  it('keeps clarification questions and the mock mode flag', () => {
    store.send('שלום');
    createSession();
    expectChat().flush(chatResponse({
      responseType: 'clarification', products: [], message: 'איזה סוג מוצר?', clarification: { question: 'איזה סוג מוצר?' },
    }));
    expect(store.entries()[1].clarification).toBe('איזה סוג מוצר?');
    expect(store.isMock()).toBe(true);
  });

  it('handles 409 session_conflict without resending: restores the draft and refreshes state read-only', () => {
    store.send('ובשחור?');
    createSession();
    expectChat().flush(errorBody('session_conflict'), { status: 409, statusText: 'Conflict' });

    expect(store.entries().at(-1)).toMatchObject({ role: 'system', isError: true, text: ERROR_MESSAGES.session_conflict });
    expect(store.draft()).toBe('ובשחור?');
    const refresh = http.expectOne('/api/sessions/s1');
    expect(refresh.request.method).toBe('GET');
    refresh.flush({
      sessionId: 's1', version: 3, appliedFilters: { ...EMPTY_FILTERS, color: 'black' }, preferences: {},
      lastResults: [], messages: [], expiresAt: '',
    });
    expect(store.filters()?.color).toBe('black');
    http.expectNone('/api/chat'); // no automatic retry
  });

  it('forgets an expired or foreign session and creates a new one on the next message', () => {
    store.send('א');
    createSession();
    expectChat().flush(errorBody('session_not_found'), { status: 404, statusText: 'Not Found' });
    expect(store.entries().at(-1)?.text).toBe(ERROR_MESSAGES.session_expired);
    expect(TestBed.inject(SessionStorageService).load()).toBeNull();

    store.send('ב');
    createSession();
    expectChat().flush(chatResponse());
  });

  it('does not retry ambiguous network failures', () => {
    store.send('א');
    createSession();
    expectChat().error(new ProgressEvent('error'), { status: 0 });
    expect(store.entries().at(-1)?.text).toBe(ERROR_MESSAGES.backend_unavailable);
    http.expectOne('/api/sessions/s1').flush({}, { status: 503, statusText: 'Unavailable' });
    http.expectNone('/api/chat');
    expect(store.loading()).toBe(false);
  });

  it('maps AI errors to safe Hebrew messages without server details', () => {
    store.send('א');
    createSession();
    expectChat().flush(errorBody('ai_unavailable', 'Internal stack trace'), { status: 503, statusText: 'Unavailable' });
    expect(store.entries().at(-1)?.text).toBe(ERROR_MESSAGES.ai_unavailable);
    expect(store.entries().at(-1)?.text).not.toContain('stack');
  });

  it('starts a new conversation by dropping the local session', () => {
    store.send('א');
    createSession();
    expectChat().flush(chatResponse());
    store.startNewConversation();
    expect(store.entries()).toEqual([]);
    expect(store.chips()).toEqual([]);
    expect(TestBed.inject(SessionStorageService).load()).toBeNull();
  });

  it('restores filters, preferences and message text from a stored session', () => {
    TestBed.inject(SessionStorageService).save({ sessionId: 's9', token: 'tok9' });
    store.init();
    http.expectOne('/api/catalog/categories').flush([]);
    http.expectOne('/api/catalog/colors').flush([]);
    const request = http.expectOne('/api/sessions/s9');
    expect(request.request.headers.get(SESSION_TOKEN_HEADER)).toBe('tok9');
    request.flush({
      sessionId: 's9', version: 2, appliedFilters: { ...EMPTY_FILTERS, size: '38' }, preferences: { style: 'אלגנטי' },
      lastResults: [],
      messages: [{ role: 'user', content: 'נעליים', createdAt: '' }, { role: 'assistant', content: 'מצאתי', createdAt: '' }],
      expiresAt: '',
    });
    expect(store.entries().map((entry) => entry.text)).toEqual(['נעליים', 'מצאתי']);
    expect(store.chips().map((chip) => chip.value)).toEqual(['38', 'אלגנטי']);
  });

  it('sends product actions as position references to the previous list', () => {
    store.send('א');
    createSession();
    expectChat().flush(chatResponse());
    store.requestAvailability(2);
    expect(expectChat().request.body.message).toBe('האם מוצר 2 במלאי?');
  });
});
