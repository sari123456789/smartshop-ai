import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { chatResponse } from '../../testing/fixtures';
import { ChatApiService, SESSION_TOKEN_HEADER } from './chat-api.service';

describe('ChatApiService', () => {
  let api: ChatApiService;
  let http: HttpTestingController;
  const credentials = { sessionId: 'abc', token: 'secret-token' };

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    api = TestBed.inject(ChatApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('sends a typed chat request to the relative C# endpoint with the session token header', () => {
    let received = '';
    api.sendMessage(credentials, 'נעליים', false).subscribe((response) => (received = response.responseType));

    const request = http.expectOne('/api/chat');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ sessionId: 'abc', message: 'נעליים', resetSession: false });
    expect(request.request.headers.get(SESSION_TOKEN_HEADER)).toBe('secret-token');
    expect(request.request.urlWithParams).not.toContain('secret-token');
    request.flush(chatResponse());
    expect(received).toBe('recommendations');
  });

  it('creates sessions without sending any token', () => {
    api.createSession().subscribe();
    const request = http.expectOne('/api/sessions');
    expect(request.request.method).toBe('POST');
    expect(request.request.headers.has(SESSION_TOKEN_HEADER)).toBe(false);
    request.flush({ sessionId: 'abc', sessionToken: 't', expiresAt: '2026-12-13T00:00:00Z' });
  });

  it('reads session state with the token header and an encoded id', () => {
    api.getSession({ sessionId: 'a/b', token: 't' }).subscribe();
    const request = http.expectOne('/api/sessions/a%2Fb');
    expect(request.request.headers.get(SESSION_TOKEN_HEADER)).toBe('t');
    request.flush({});
  });

  it('never sends the token to catalog lookups', () => {
    api.getCategories().subscribe();
    api.getColors().subscribe();
    for (const url of ['/api/catalog/categories', '/api/catalog/colors']) {
      const request = http.expectOne(url);
      expect(request.request.headers.has(SESSION_TOKEN_HEADER)).toBe(false);
      request.flush([]);
    }
  });
});
