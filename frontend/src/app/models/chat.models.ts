import { ProductCard, ResponseType } from './api.models';

/** One rendered entry in the conversation. Text is always rendered as text, never as HTML. */
export interface ChatEntry {
  id: number;
  role: 'user' | 'assistant' | 'system';
  text: string;
  responseType?: ResponseType;
  products: ProductCard[];
  alternatives: ProductCard[];
  clarification?: string;
  isError?: boolean;
  /** True only for the latest result list; positions refer to that list on the server. */
  actionable?: boolean;
}

export interface SessionCredentials {
  sessionId: string;
  token: string;
}

export interface Chip {
  key: string;
  label: string;
  value: string;
  kind: 'filter' | 'preference';
}
