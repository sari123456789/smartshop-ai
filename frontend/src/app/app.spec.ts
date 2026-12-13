import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { chatResponse } from '../testing/fixtures';
import { App, SUGGESTED_QUERIES } from './app';

describe('App', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    sessionStorage.clear();
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function start(): ComponentFixture<App> {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    http.expectOne('/api/catalog/categories').flush([]);
    http.expectOne('/api/catalog/colors').flush([]);
    return fixture;
  }

  it('shows suggestions before the conversation and no mock badge yet', () => {
    const element: HTMLElement = start().nativeElement;
    expect(element.querySelectorAll('.suggestion')).toHaveLength(SUGGESTED_QUERIES.length);
    expect(element.querySelector('.mock-badge')).toBeNull();
  });

  it('sends a suggestion, disables sending while loading and shows the mock badge afterwards', async () => {
    const fixture = start();
    const element: HTMLElement = fixture.nativeElement;
    (element.querySelector('.suggestion') as HTMLButtonElement).click();
    fixture.detectChanges();

    expect((element.querySelector('.send') as HTMLButtonElement).disabled).toBe(true);
    expect(element.querySelector('[role="status"]')).not.toBeNull();

    http.expectOne('/api/sessions').flush({ sessionId: 's1', sessionToken: 'tok', expiresAt: '' });
    http.expectOne('/api/chat').flush(chatResponse());
    fixture.detectChanges();
    await fixture.whenStable();

    expect(element.querySelector('.mock-badge')?.textContent).toContain('Mock');
    expect(element.querySelectorAll('app-product-card')).toHaveLength(1);
    expect(element.querySelector('.suggestion')).toBeNull();
  });
});
