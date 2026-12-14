import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { CatalogProduct, toCard } from '../services/catalog-api.service';
import { CATALOG_PAGE_SIZE, CatalogPageComponent } from './catalog-page.component';

function product(id: number, overrides: Partial<CatalogProduct> = {}): CatalogProduct {
  return {
    id, name: `מוצר ${id}`, description: 'תיאור', categoryNameHe: 'נעליים', categorySlug: 'shoes', targetAudience: 'women', tags: [],
    imagePath: null,
    variants: [
      { id: id * 10, colorNameHe: 'שחור', colorSlug: 'black', colorHexCode: '#000', size: '38', sizeSystem: 'EU', sizeType: 'footwear', sku: 's', price: 199, stockQuantity: 0 },
      { id: id * 10 + 1, colorNameHe: 'לבן', colorSlug: 'white', colorHexCode: '#fff', size: '39', sizeSystem: 'EU', sizeType: 'footwear', sku: 't', price: 209, stockQuantity: 2 },
    ],
    ...overrides,
  };
}

describe('CatalogPageComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function render(): ComponentFixture<CatalogPageComponent> {
    const fixture = TestBed.createComponent(CatalogPageComponent);
    fixture.detectChanges();
    http.expectOne('/api/catalog/categories').flush([{ id: 1, nameHe: 'נעליים', slug: 'shoes' }, { id: 2, nameHe: 'תיקים', slug: 'bags' }]);
    return fixture;
  }

  function expectSearch(): TestRequest {
    return http.expectOne((request) => request.url === '/api/products/search');
  }

  it('loads pages with "show more" until the catalog ends, without duplicates', () => {
    const fixture = render();
    const first = expectSearch();
    expect(first.request.params.get('offset')).toBe('0');
    expect(first.request.params.get('limit')).toBe(String(CATALOG_PAGE_SIZE + 1));
    first.flush(Array.from({ length: CATALOG_PAGE_SIZE + 1 }, (_, index) => product(index + 1)));
    fixture.detectChanges();
    const element: HTMLElement = fixture.nativeElement;
    expect(element.querySelectorAll('app-product-card')).toHaveLength(CATALOG_PAGE_SIZE);

    (element.querySelector('.more') as HTMLButtonElement).click();
    const second = expectSearch();
    expect(second.request.params.get('offset')).toBe(String(CATALOG_PAGE_SIZE));
    second.flush([product(CATALOG_PAGE_SIZE + 1), product(CATALOG_PAGE_SIZE + 2)]);
    fixture.detectChanges();

    expect(element.querySelectorAll('app-product-card')).toHaveLength(CATALOG_PAGE_SIZE + 2);
    expect(element.querySelector('.more')).toBeNull();
  });

  it('filters by category from the catalog categories', () => {
    const fixture = render();
    expectSearch().flush([product(1)]);
    fixture.detectChanges();
    const element: HTMLElement = fixture.nativeElement;

    const bags = [...element.querySelectorAll('.filter')].find((button) => button.textContent?.includes('תיקים')) as HTMLButtonElement;
    bags.click();
    const request = expectSearch();
    expect(request.request.params.get('category')).toBe('bags');
    expect(request.request.params.get('offset')).toBe('0');
    request.flush([]);
    fixture.detectChanges();

    expect(element.querySelector('.state.empty')?.textContent).toContain('אין מוצרים');
    expect(bags.getAttribute('aria-pressed')).toBe('true');
  });

  it('shows a loading state and an error with retry', () => {
    const fixture = render();
    const element: HTMLElement = fixture.nativeElement;
    expect(element.querySelector('.state.loading')).not.toBeNull();

    expectSearch().flush('down', { status: 503, statusText: 'Service Unavailable' });
    fixture.detectChanges();
    expect(element.querySelector('.state.error')).not.toBeNull();

    (element.querySelector('.retry') as HTMLButtonElement).click();
    expectSearch().flush([product(1)]);
    fixture.detectChanges();
    expect(element.querySelector('.state.error')).toBeNull();
    expect(element.querySelectorAll('app-product-card')).toHaveLength(1);
  });

  it('maps a catalog product to one card: an in-stock variant first, the others as options', () => {
    const card = toCard(product(3), 7);
    expect(card.position).toBe(7);
    expect(card.variantId).toBe(31);              // הווריאנט שבמלאי
    expect(card.availability).toBe('low_stock');  // 2 יחידות = מלאי מוגבל, כמו בשרת
    expect(card.otherOptions?.map((option) => option.availability)).toEqual(['out_of_stock']);
  });
});
