import { TestBed } from '@angular/core/testing';
import { SessionStorageService } from './session-storage.service';

describe('SessionStorageService', () => {
  let service: SessionStorageService;

  beforeEach(() => {
    sessionStorage.clear();
    localStorage.clear();
    service = TestBed.inject(SessionStorageService);
  });

  it('stores credentials in sessionStorage only', () => {
    service.save({ sessionId: 's', token: 't' });
    expect(service.load()).toEqual({ sessionId: 's', token: 't' });
    expect(localStorage.length).toBe(0);
  });

  it('clears credentials', () => {
    service.save({ sessionId: 's', token: 't' });
    service.clear();
    expect(service.load()).toBeNull();
  });

  it('ignores corrupted or malformed values', () => {
    sessionStorage.setItem('smartshop.session', '{not json');
    expect(service.load()).toBeNull();
    sessionStorage.setItem('smartshop.session', JSON.stringify({ sessionId: 1 }));
    expect(service.load()).toBeNull();
  });
});
