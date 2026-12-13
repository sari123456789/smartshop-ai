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
  category: string | null;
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
  /** Only with soft preferences: "matched" = verified catalog evidence, "unverified" = passes filters only. */
  preferenceMatch?: 'matched' | 'unverified' | null;
  /** Verified catalog text supporting the preference (never model-written). */
  matchReason?: string | null;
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
