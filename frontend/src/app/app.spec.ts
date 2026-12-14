import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { chatResponse } from '../testing/fixtures';
import { App, SUGGESTED_QUERIES } from './app';
import { routes } from './app.routes';
import { ChatStore } from './state/chat.store';

describe('App', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    sessionStorage.clear();
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter(routes)],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  async function start(url = '/'): Promise<ComponentFixture<App>> {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    http.expectOne('/api/catalog/categories').flush([]);
    http.expectOne('/api/catalog/colors').flush([]);
    await TestBed.inject(Router).navigateByUrl(url);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  }

  async function navigate(fixture: ComponentFixture<App>, url: string): Promise<void> {
    await TestBed.inject(Router).navigateByUrl(url);
    fixture.detectChanges();
    await fixture.whenStable();
  }

  it('shows suggestions before the conversation and no mock badge yet', async () => {
    const element: HTMLElement = (await start()).nativeElement;
    expect(element.querySelectorAll('.suggestion')).toHaveLength(SUGGESTED_QUERIES.length);
    expect(element.querySelector('.mock-badge')).toBeNull();
  });

  it('sends a suggestion, disables sending while loading and shows the mock badge afterwards', async () => {
    const fixture = await start();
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

  it('keeps the conversation when moving to the catalog and back', async () => {
    const fixture = await start();
    const element: HTMLElement = fixture.nativeElement;
    TestBed.inject(ChatStore).send('נעליים');
    http.expectOne('/api/sessions').flush({ sessionId: 's1', sessionToken: 'tok', expiresAt: '' });
    http.expectOne('/api/chat').flush(chatResponse());
    fixture.detectChanges();

    await navigate(fixture, '/catalog');
    // עמוד הקטלוג פונה רק ל-API של הקטלוג - לא לצ'אט ולא לסשן.
    http.expectOne('/api/catalog/categories').flush([]);
    http.expectOne((request) => request.url === '/api/products/search').flush([]);
    fixture.detectChanges();
    expect(element.querySelector('app-catalog-page')).not.toBeNull();
    expect(element.querySelector('a.active')?.textContent).toContain('קטלוג');

    await navigate(fixture, '/');
    expect(element.querySelectorAll('app-product-card')).toHaveLength(1);
    expect(element.textContent).toContain('נעליים');
    expect(TestBed.inject(ChatStore).entries()).toHaveLength(2);
  });
});
