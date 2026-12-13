import { Injectable } from '@angular/core';
import { SessionCredentials } from '../models/chat.models';

const STORAGE_KEY = 'smartshop.session';

/**
 * Keeps the anonymous session credentials for this browser tab only (sessionStorage):
 * the token is an ownership secret, so it should not outlive the tab like localStorage would.
 */
@Injectable({ providedIn: 'root' })
export class SessionStorageService {
  load(): SessionCredentials | null {
    try {
      const raw = sessionStorage.getItem(STORAGE_KEY);
      if (!raw) {
        return null;
      }
      const parsed: unknown = JSON.parse(raw);
      return isCredentials(parsed) ? parsed : null;
    } catch {
      return null;
    }
  }

  save(credentials: SessionCredentials): void {
    try {
      sessionStorage.setItem(STORAGE_KEY, JSON.stringify(credentials));
    } catch {
      // Storage may be unavailable (private mode); the session then lasts for this page only.
    }
  }

  clear(): void {
    try {
      sessionStorage.removeItem(STORAGE_KEY);
    } catch {
      // Ignore unavailable storage.
    }
  }
}

function isCredentials(value: unknown): value is SessionCredentials {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as Record<string, unknown>;
  return typeof candidate['sessionId'] === 'string' && typeof candidate['token'] === 'string';
}
