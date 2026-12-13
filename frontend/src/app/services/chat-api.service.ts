import { HttpClient, HttpHeaders } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import {
  CategoryDto,
  ChatRequest,
  ChatResponse,
  ColorDto,
  CreateSessionResponse,
  SessionState,
} from '../models/api.models';
import { SessionCredentials } from '../models/chat.models';

export const SESSION_TOKEN_HEADER = 'X-Session-Token';

/**
 * Talks only to the C# API, using relative URLs (same origin in production, dev proxy locally).
 * The session token is attached explicitly per call, never through a global interceptor,
 * so it cannot leak to any other host.
 */
@Injectable({ providedIn: 'root' })
export class ChatApiService {
  private readonly http = inject(HttpClient);

  createSession(): Observable<CreateSessionResponse> {
    return this.http.post<CreateSessionResponse>('/api/sessions', null);
  }

  getSession(credentials: SessionCredentials): Observable<SessionState> {
    return this.http.get<SessionState>(`/api/sessions/${encodeURIComponent(credentials.sessionId)}`, {
      headers: this.authHeaders(credentials),
    });
  }

  sendMessage(credentials: SessionCredentials, message: string, resetSession = false): Observable<ChatResponse> {
    const body: ChatRequest = { sessionId: credentials.sessionId, message, resetSession };
    return this.http.post<ChatResponse>('/api/chat', body, { headers: this.authHeaders(credentials) });
  }

  getCategories(): Observable<CategoryDto[]> {
    return this.http.get<CategoryDto[]>('/api/catalog/categories');
  }

  getColors(): Observable<ColorDto[]> {
    return this.http.get<ColorDto[]>('/api/catalog/colors');
  }

  private authHeaders(credentials: SessionCredentials): HttpHeaders {
    return new HttpHeaders({ [SESSION_TOKEN_HEADER]: credentials.token });
  }
}
