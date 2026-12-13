import { ChatResponse, ProductCard, SearchFilters } from '../app/models/api.models';

export const EMPTY_FILTERS: SearchFilters = {
  category: null, color: null, size: null, sizeType: null, sizeSystem: null,
  targetAudience: null, minPrice: null, maxPrice: null,
};

export function product(overrides: Partial<ProductCard> = {}): ProductCard {
  return {
    position: 1, productId: 7, variantId: 25, name: 'Cedar High Top',
    description: 'נעלי בד גבוהות בסגנון קלאסי עם ריפוד סביב הקרסול.', category: 'נעליים',
    color: 'לבן', colorHex: '#FFFFFF', size: '38', price: 219, availability: 'in_stock',
    imagePath: null, difference: null, ...overrides,
  };
}

export function chatResponse(overrides: Partial<ChatResponse> = {}): ChatResponse {
  return {
    requestId: 'r1', sessionId: 's1', sessionVersion: 1, responseType: 'recommendations',
    message: '[מצב בדיקה – מודל דטרמיניסטי] מצאתי מוצר אחד', appliedFilters: { ...EMPTY_FILTERS, category: 'shoes' },
    products: [product()], alternatives: [], clarification: null, error: null, aiMode: 'mock',
    appliedPreferences: {}, ...overrides,
  };
}

export function errorBody(code: string, message = 'שגיאה'): ChatResponse {
  return chatResponse({ responseType: 'error', products: [], error: { code, message }, sessionVersion: null });
}
