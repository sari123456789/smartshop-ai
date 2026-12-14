import { Injectable, computed, inject, signal } from '@angular/core';
import { Observable, finalize, map, of, switchMap, tap } from 'rxjs';
import { ChatResponse, MAX_MESSAGE_CHARS, Preferences, SearchFilters } from '../models/api.models';
import { ChatEntry, Chip, SessionCredentials } from '../models/chat.models';
import { ChatApiService } from '../services/chat-api.service';
import { ERROR_MESSAGES, classifyError, isAmbiguous, readAiMode } from '../services/error-messages';
import { SessionStorageService } from '../services/session-storage.service';

const AUDIENCE_LABELS: Record<string, string> = { women: 'נשים', men: 'גברים', unisex: 'יוניסקס' };
const PREFERENCE_LABELS: Record<string, string> = { feature: 'תכונה', style: 'סגנון', occasion: 'מתאים ל', material: 'חומר' };
const LIST_TYPES = new Set(['recommendations', 'alternatives']);

/**
 * Application state for the chat, kept in signals. The server is the source of truth:
 * filters, preferences and product facts are only displayed as returned by the C# API.
 */
@Injectable({ providedIn: 'root' })
export class ChatStore {
  private readonly api = inject(ChatApiService);
  private readonly storage = inject(SessionStorageService);
  private nextId = 1;
  private credentials: SessionCredentials | null = null;

  readonly entries = signal<ChatEntry[]>([]);
  readonly filters = signal<SearchFilters | null>(null);
  readonly preferences = signal<Preferences>({});
  readonly loading = signal(false);
  readonly aiMode = signal<string | null>(null);
  /** Text put back into the input after a failure, so the user can decide whether to resend. */
  readonly draft = signal('');
  private readonly categoryLabels = signal<Record<string, string>>({});
  private readonly colorLabels = signal<Record<string, string>>({});

  readonly isMock = computed(() => this.aiMode() === 'mock');
  readonly hasConversation = computed(() => this.entries().length > 0);
  readonly chips = computed<Chip[]>(() => [...this.filterChips(), ...this.preferenceChips()]);

  init(): void {
    this.api.getCategories().subscribe({
      next: (items) => this.categoryLabels.set(Object.fromEntries(items.map((item) => [item.slug, item.nameHe]))),
      error: () => undefined, // chips fall back to slugs
    });
    this.api.getColors().subscribe({
      next: (items) => this.colorLabels.set(Object.fromEntries(items.map((item) => [item.slug, item.nameHe]))),
      error: () => undefined,
    });

    this.credentials = this.storage.load();
    if (!this.credentials) {
      return;
    }
    this.api.getSession(this.credentials).subscribe({
      next: (state) => {
        this.filters.set(state.appliedFilters);
        this.preferences.set(state.preferences ?? {});
        // Only text is stored server-side; product cards from earlier turns are not re-rendered.
        this.entries.set(state.messages.map((message) => this.entry(message.role, message.content)));
      },
      error: () => this.forgetSession(),
    });
  }

  /** Returns false when the message was not sent (empty, too long, or a request is already running). */
  send(text: string, resetSession = false): boolean {
    const message = text.trim();
    if (!message || message.length > MAX_MESSAGE_CHARS || this.loading()) {
      return false;
    }
    this.loading.set(true);
    this.draft.set('');
    this.append(this.entry('user', message));

    this.ensureSession()
      .pipe(
        switchMap((credentials) => this.api.sendMessage(credentials, message, resetSession)),
        finalize(() => this.loading.set(false)),
      )
      .subscribe({
        next: (response) => this.applyResponse(response),
        error: (error: unknown) => this.applyError(error, message),
      });
    return true;
  }

  requestDetails(position: number): boolean {
    return this.send(`פרטים על מוצר ${position}`);
  }

  /**
   * כפתור "עוד": שולח הודעת שיחה רגילה. העימוד עצמו נשאר ב-C# (intent=more ו-ShownProductIds בסשן) -
   * אין כאן מקור אמת נוסף לעימוד.
   */
  requestMore(): boolean {
    return this.send('תראה לי עוד');
  }

  requestAvailability(position: number): boolean {
    return this.send(`האם מוצר ${position} במלאי?`);
  }

  /** Starts a fresh anonymous session; the old one simply expires on the server. */
  startNewConversation(): void {
    if (this.loading()) {
      return;
    }
    this.forgetSession();
    this.entries.set([]);
    this.filters.set(null);
    this.preferences.set({});
    this.draft.set('');
  }

  private ensureSession(): Observable<SessionCredentials> {
    if (this.credentials) {
      return of(this.credentials);
    }
    return this.api.createSession().pipe(
      map((created) => ({ sessionId: created.sessionId, token: created.sessionToken })),
      tap((credentials) => {
        this.credentials = credentials;
        this.storage.save(credentials);
      }),
    );
  }

  private applyResponse(response: ChatResponse): void {
    this.aiMode.set(response.aiMode);
    this.filters.set(response.appliedFilters);
    this.preferences.set(response.appliedPreferences ?? {});
    const isNewList = LIST_TYPES.has(response.responseType);
    if (isNewList || response.responseType === 'reset' || response.responseType === 'no_matches') {
      // Positions on the server now refer to the new list (or to nothing).
      this.entries.update((entries) => entries.map((entry) => ({ ...entry, actionable: false })));
    }
    this.append({
      ...this.entry('assistant', response.message),
      responseType: response.responseType,
      products: response.products,
      alternatives: response.alternatives,
      clarification: response.clarification?.question,
      actionable: isNewList,
      summary: response.resultSummary ?? null,
    });
  }

  private applyError(error: unknown, message: string): void {
    const kind = classifyError(error);
    const mode = readAiMode(error);
    if (mode) {
      this.aiMode.set(mode);
    }
    this.append({ ...this.entry('system', ERROR_MESSAGES[kind]), isError: true });
    // Never resend automatically; give the text back so the user decides.
    this.draft.set(message);

    if (kind === 'session_expired') {
      this.forgetSession();
    } else if (kind === 'session_conflict' || isAmbiguous(kind)) {
      this.refreshSession();
    }
  }

  /** Read-only reconciliation with the server after a conflict or an ambiguous failure. */
  private refreshSession(): void {
    if (!this.credentials) {
      return;
    }
    this.api.getSession(this.credentials).subscribe({
      next: (state) => {
        this.filters.set(state.appliedFilters);
        this.preferences.set(state.preferences ?? {});
      },
      error: (error: unknown) => {
        if (classifyError(error) === 'session_expired') {
          this.forgetSession();
        }
      },
    });
  }

  private forgetSession(): void {
    this.credentials = null;
    this.storage.clear();
  }

  private append(entry: ChatEntry): void {
    this.entries.update((entries) => [...entries, entry]);
  }

  private entry(role: ChatEntry['role'], text: string): ChatEntry {
    return { id: this.nextId++, role, text, products: [], alternatives: [] };
  }

  private filterChips(): Chip[] {
    const filters = this.filters();
    if (!filters) {
      return [];
    }
    const chips: Chip[] = [];
    const add = (key: string, label: string, value: string | null | undefined) => {
      if (value) {
        chips.push({ key, label, value, kind: 'filter' });
      }
    };
    // היקף הקטגוריות: כל הקטלוג, או רשימת סוגי המוצרים בשמותיהם בעברית (תאימות: category יחיד מגרסה קודמת).
    const categories = filters.categories?.length ? filters.categories : filters.category ? [filters.category] : [];
    add('category', categories.length > 1 ? 'קטגוריות' : 'קטגוריה',
      filters.allCategories ? 'כל הקטלוג' : categories.map((slug) => this.categoryLabels()[slug] ?? slug).join(', ') || null);
    add('color', 'צבע', filters.color ? (this.colorLabels()[filters.color] ?? filters.color) : null);
    add('size', 'מידה', filters.size);
    add('targetAudience', 'קהל', filters.targetAudience ? (AUDIENCE_LABELS[filters.targetAudience] ?? filters.targetAudience) : null);
    add('minPrice', 'מחיר מינימלי', filters.minPrice != null ? `₪${filters.minPrice}` : null);
    add('maxPrice', 'עד מחיר', filters.maxPrice != null ? `₪${filters.maxPrice}` : null);
    return chips;
  }

  private preferenceChips(): Chip[] {
    return Object.entries(this.preferences())
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([key, value]) => ({ key: `preference.${key}`, label: PREFERENCE_LABELS[key] ?? key, value, kind: 'preference' }));
  }
}
