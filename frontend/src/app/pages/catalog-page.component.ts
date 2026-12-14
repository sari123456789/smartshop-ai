import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { ProductCardComponent } from '../components/product-card/product-card.component';
import { CategoryDto, ProductCard } from '../models/api.models';
import { CatalogApiService } from '../services/catalog-api.service';

export const CATALOG_PAGE_SIZE = 12;

/**
 * עמוד קטלוג עצמאי (בלי AI): כל המוצרים בעמודים של 12 עם "הצג עוד", וסינון לפי קטגוריה.
 * משתמש בכרטיס המוצר של הצ'אט. לא נוגע במצב השיחה (ChatStore).
 */
@Component({
  selector: 'app-catalog-page',
  imports: [ProductCardComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="catalog" aria-labelledby="catalog-title">
      <h2 id="catalog-title">קטלוג המוצרים</h2>

      <div class="filters" role="group" aria-label="סינון לפי קטגוריה">
        <button type="button" class="filter" [class.active]="category() === null" [attr.aria-pressed]="category() === null"
                (click)="select(null)">הכל</button>
        @for (item of categories(); track item.slug) {
          <button type="button" class="filter" [class.active]="category() === item.slug" [attr.aria-pressed]="category() === item.slug"
                  (click)="select(item.slug)">{{ item.nameHe }}</button>
        }
      </div>

      @if (error()) {
        <p class="state error" role="alert">
          לא ניתן היה לטעון את הקטלוג כרגע.
          <button type="button" class="retry" (click)="reload()">נסו שוב</button>
        </p>
      }

      @if (products().length > 0) {
        <ul class="grid" aria-live="polite">
          @for (product of products(); track product.productId) {
            <li><app-product-card [product]="product" /></li>
          }
        </ul>
      } @else if (!loading() && !error()) {
        <p class="state empty">אין מוצרים להצגה בקטגוריה הזו.</p>
      }

      @if (loading()) {
        <p class="state loading" role="status">טוען מוצרים…</p>
      } @else if (hasMore() && !error()) {
        <button type="button" class="more" (click)="loadMore()">הצג עוד</button>
      }
    </section>
  `,
  styles: `
    :host { display: block; overflow-y: auto; min-height: 0; }
    .catalog { padding: 1rem; display: flex; flex-direction: column; gap: 1rem; }
    h2 { margin: 0; font-size: 1.15rem; }
    .filters { display: flex; flex-wrap: wrap; gap: .5rem; }
    .filter { border: 1px solid var(--border); background: var(--surface); color: var(--text); border-radius: 999px;
      padding: .3rem .9rem; font: inherit; cursor: pointer; }
    .filter.active { border-color: var(--accent); background: var(--accent-soft); color: var(--accent); font-weight: 700; }
    .grid { list-style: none; margin: 0; padding: 0; display: grid; gap: .75rem; grid-template-columns: repeat(auto-fill, minmax(15rem, 1fr)); }
    .state { margin: 0; color: var(--muted); text-align: center; }
    .state.error { color: var(--danger); }
    .retry, .more { border: 1px solid var(--accent); color: var(--accent); background: transparent; border-radius: 8px;
      padding: .4rem .9rem; font: inherit; cursor: pointer; }
    .more { align-self: center; }
  `,
})
export class CatalogPageComponent implements OnInit {
  private readonly api = inject(CatalogApiService);

  readonly categories = signal<CategoryDto[]>([]);
  readonly category = signal<string | null>(null);
  readonly products = signal<ProductCard[]>([]);
  readonly loading = signal(false);
  readonly error = signal(false);
  readonly hasMore = signal(false);

  ngOnInit(): void {
    // רשימת הקטגוריות לסינון; אם נכשלת, הקטלוג עדיין מוצג ("הכל").
    this.api.getCategories().subscribe({ next: (items) => this.categories.set(items), error: () => this.categories.set([]) });
    this.reload();
  }

  select(category: string | null): void {
    if (category === this.category() && !this.error()) {
      return;
    }
    this.category.set(category);
    this.reload();
  }

  reload(): void {
    this.products.set([]);
    this.load(0);
  }

  loadMore(): void {
    this.load(this.products().length);
  }

  private load(offset: number): void {
    this.loading.set(true);
    this.error.set(false);
    const category = this.category();
    this.api.getPage(category, offset, CATALOG_PAGE_SIZE).subscribe({
      next: (page) => {
        if (category !== this.category()) {
          return; // תשובה ישנה אחרי החלפת קטגוריה
        }
        this.products.update((current) => [...current, ...page.cards]);
        this.hasMore.set(page.hasMore);
        this.loading.set(false);
      },
      error: () => {
        this.error.set(true);
        this.loading.set(false);
      },
    });
  }
}
