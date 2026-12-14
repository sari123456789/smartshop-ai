import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { Availability, CategoryDto, ProductCard, VariantChoice } from '../models/api.models';

/** מוצר כפי שה-API הציבורי של הקטלוג מחזיר (ProductCatalogDto ב-C#). */
export interface CatalogProduct {
  id: number;
  name: string;
  description: string;
  categoryNameHe: string;
  categorySlug: string;
  targetAudience: string;
  tags: string[];
  imagePath: string | null;
  variants: CatalogVariant[];
}

export interface CatalogVariant {
  id: number;
  colorNameHe: string;
  colorSlug: string;
  colorHexCode: string;
  size: string;
  sizeSystem: string;
  sizeType: string;
  sku: string;
  price: number;
  stockQuantity: number;
}

export interface CatalogPage {
  cards: ProductCard[];
  hasMore: boolean;
}

/** אותה הגדרת מלאי כמו בשרת (StockLevels): 1-3 יחידות = מלאי מוגבל. */
export function availabilityOf(quantity: number): Availability {
  return quantity <= 0 ? 'out_of_stock' : quantity <= 3 ? 'low_stock' : 'in_stock';
}

/**
 * עמוד הקטלוג: קורא רק ל-API הציבורי של הקטלוג ב-C# (/api/products/search, /api/catalog/categories).
 * אין כאן קריאה לצ'אט, ל-Gemini, ל-Python, ל-MCP או ל-Embeddings.
 */
@Injectable({ providedIn: 'root' })
export class CatalogApiService {
  private readonly http = inject(HttpClient);

  getCategories(): Observable<CategoryDto[]> {
    return this.http.get<CategoryDto[]>('/api/catalog/categories');
  }

  /** עמוד של מוצרים לפי הסדר הקבוע של השרת. מבקש מוצר אחד יותר מגודל העמוד כדי לדעת אם יש עוד. */
  getPage(category: string | null, offset: number, pageSize: number): Observable<CatalogPage> {
    let params = new HttpParams().set('offset', offset).set('limit', pageSize + 1);
    if (category) {
      params = params.set('category', category);
    }
    return this.http.get<CatalogProduct[]>('/api/products/search', { params }).pipe(
      map((products) => ({
        cards: products.slice(0, pageSize).map((product, index) => toCard(product, offset + index + 1)),
        hasMore: products.length > pageSize,
      })),
    );
  }
}

/**
 * ממיר מוצר קטלוג לכרטיס הקיים של הצ'אט: הווריאנט הראשון שבמלאי הוא הכרטיס, ושאר הווריאנטים מוצגים
 * כ"אפשרויות נוספות" - אותה תצוגה של כרטיס אחד למוצר כמו בחלופות. כל העובדות מגיעות כפי שהשרת החזיר.
 */
export function toCard(product: CatalogProduct, position: number): ProductCard {
  const [main, ...others] = [...product.variants].sort((a, b) => Number(b.stockQuantity > 0) - Number(a.stockQuantity > 0));
  return {
    position,
    productId: product.id,
    variantId: main.id,
    name: product.name,
    description: product.description,
    category: product.categoryNameHe,
    color: main.colorNameHe,
    colorHex: main.colorHexCode,
    size: main.size,
    price: main.price,
    availability: availabilityOf(main.stockQuantity),
    imagePath: product.imagePath,
    difference: null,
    otherOptions: others.map(
      (variant): VariantChoice => ({
        variantId: variant.id,
        color: variant.colorNameHe,
        size: variant.size,
        price: variant.price,
        availability: availabilityOf(variant.stockQuantity),
        difference: null,
      }),
    ),
  };
}
