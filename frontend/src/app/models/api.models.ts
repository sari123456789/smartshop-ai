// Contracts mirror backend/SmartShop.Api/Chat/ChatDtos.cs and Agent/AgentState.cs (camelCase JSON).

export type ResponseType =
  | 'recommendations'
  | 'alternatives'
  | 'product_details'
  | 'availability'
  | 'clarification'
  | 'no_matches'
  | 'out_of_scope'
  | 'reset'
  | 'conversational'
  | 'error';

export type AiMode = 'mock' | 'vertex' | 'unknown';

/** Error codes produced by ChatService (ChatService.cs, MapAiError). */
export type ChatErrorCode =
  | 'session_not_found'
  | 'invalid_message'
  | 'session_conflict'
  | 'timeout'
  | 'catalog_unavailable'
  | 'model_unavailable'
  | 'ai_unavailable'
  | 'validation_failed'
  | 'limit_exceeded';

export interface SearchFilters {
  /** תאימות: מתמלא רק כשיש קטגוריה אחת. מקור האמת הוא categories / allCategories. */
  category: string | null;
  /** קבוצת סוגי המוצרים בחיפוש (ממוינת). null = טרם הוגדר. */
  categories?: string[] | null;
  /** חיפוש מפורש בכל הקטלוג. */
  allCategories?: boolean;
  color: string | null;
  size: string | null;
  sizeType: string | null;
  sizeSystem: string | null;
  targetAudience: string | null;
  minPrice: number | null;
  maxPrice: number | null;
}

export type Preferences = Record<string, string>;

export type Availability = 'in_stock' | 'low_stock' | 'out_of_stock';

export interface ProductCard {
  position: number;
  productId: number;
  variantId: number;
  name: string;
  description: string;
  category: string;
  color: string;
  colorHex: string;
  size: string;
  price: number;
  availability: Availability;
  imagePath: string | null;
  difference: string | null;
  /** Only with soft preferences: "matched" = every preference verified, "partial" = some, "unverified" = passes filters only. */
  preferenceMatch?: 'matched' | 'partial' | 'unverified' | null;
  /** Verified catalog text supporting the preference (never model-written). */
  matchReason?: string | null;
  /** פירוט לכל העדפה: אילו אומתו מול טקסט המוצר ואילו לא. */
  verifiedPreferences?: string[] | null;
  unverifiedPreferences?: string[] | null;
  /** הראיה לכל העדפה שאומתה: ההעדפה והציטוט מטקסט המוצר בקטלוג. */
  evidence?: PreferenceEvidence[] | null;
  /** וריאנטים נוספים של אותו מוצר (בחלופות) - כרטיס אחד למוצר. */
  otherOptions?: VariantChoice[] | null;
}

export interface PreferenceEvidence {
  preference: string;
  quote: string;
}

export interface VariantChoice {
  variantId: number;
  color: string;
  size: string;
  price: number;
  availability: 'in_stock' | 'low_stock' | 'out_of_stock' | string;
  difference: string | null;
}

export interface ChatRequest {
  sessionId: string;
  message: string;
  resetSession: boolean;
}

export interface ChatResponse {
  requestId: string;
  sessionId: string;
  sessionVersion: number | null;
  responseType: ResponseType;
  message: string;
  appliedFilters: SearchFilters;
  products: ProductCard[];
  alternatives: ProductCard[];
  clarification: { question: string } | null;
  error: { code: ChatErrorCode | string; message: string } | null;
  aiMode: AiMode | string;
  appliedPreferences: Preferences | null;
  /** עובדות העימוד מ-C# (מוצגות בנפרד מהטקסט): כמה הוצגו, מתוך כמה, והאם יש עוד. */
  resultSummary?: ResultSummary | null;
  /** מקור הטקסט: 'model' (ניסוח Gemini שעבר אימות) או 'fallback' (ניסוח דטרמיניסטי). */
  messageSource?: 'model' | 'fallback' | null;
}

export interface ResultSummary {
  shown: number;
  total: number;
  hasMore: boolean;
}

export interface CreateSessionResponse {
  sessionId: string;
  sessionToken: string;
  expiresAt: string;
}

export interface ResultReference {
  position: number;
  variantId: number;
  productId: number;
  kind: 'exact' | 'alternative';
}

export interface SessionMessage {
  role: 'user' | 'assistant';
  content: string;
  createdAt: string;
}

export interface SessionState {
  sessionId: string;
  version: number;
  appliedFilters: SearchFilters;
  preferences: Preferences;
  lastResults: ResultReference[];
  messages: SessionMessage[];
  expiresAt: string;
}

/** Catalog lookups (CatalogDtos.cs) used only to label filter chips. */
export interface CategoryDto {
  id: number;
  nameHe: string;
  slug: string;
}

export interface ColorDto {
  id: number;
  nameHe: string;
  slug: string;
  hexCode: string;
}

/** Must match ChatLimits.MaxMessageChars on the server. */
export const MAX_MESSAGE_CHARS = 1000;
