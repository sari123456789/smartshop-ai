import { ChangeDetectionStrategy, Component, OnInit, inject } from '@angular/core';
import { ChatInputComponent } from './components/chat-input/chat-input.component';
import { FilterChipsComponent } from './components/filter-chips/filter-chips.component';
import { MessageListComponent } from './components/message-list/message-list.component';
import { ChatStore } from './state/chat.store';

export const SUGGESTED_QUERIES = [
  'אני מחפשת נעליים לבנות במידה 38 עד 300 שקל',
  'נעליים נוחות להליכה במידה 38 עד 300 שקל',
  'חצאית אלגנטית לעבודה',
  'מעיל לחורף לנשים',
];

@Component({
  selector: 'app-root',
  imports: [ChatInputComponent, FilterChipsComponent, MessageListComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="shell">
      <header class="topbar">
        <div class="brand">
          <h1>SmartShop AI</h1>
          <span class="subtitle">עוזר קניות חכם</span>
        </div>
        @if (store.isMock()) {
          <span class="mock-badge" role="status" title="התשובות נוצרות על ידי מודל בדיקה דטרמיניסטי, לא על ידי Gemini">
            מצב בדיקה (Mock) – לא Gemini
          </span>
        }
        <button type="button" class="new-chat" (click)="store.startNewConversation()" [disabled]="store.loading()">
          שיחה חדשה
        </button>
      </header>

      <app-filter-chips [chips]="store.chips()" />

      <main class="conversation" tabindex="-1">
        @if (!store.hasConversation()) {
          <section class="welcome">
            <h2>במה אפשר לעזור?</h2>
            <p>תארו מה אתם מחפשים: סוג מוצר, צבע, מידה, תקציב, ואפילו סגנון כמו "נוח להליכה" או "אלגנטי".</p>
          </section>
        }
        <app-message-list [entries]="store.entries()" [busy]="store.loading()"
                          (details)="store.requestDetails($event)" (availability)="store.requestAvailability($event)" />
      </main>

      <footer>
        <app-chat-input [(text)]="store.draft" [busy]="store.loading()"
                        [suggestions]="store.hasConversation() ? [] : suggestions"
                        (send)="store.send($event)" />
      </footer>
    </div>
  `,
  styles: `
    .shell { display: grid; grid-template-rows: auto auto 1fr auto; height: 100dvh; max-width: 72rem; margin: 0 auto; background: var(--bg); }
    .topbar { display: flex; align-items: center; gap: 1rem; padding: .75rem 1rem; border-bottom: 1px solid var(--border); background: var(--surface); }
    .brand { display: flex; align-items: baseline; gap: .5rem; flex: 1; }
    h1 { margin: 0; font-size: 1.25rem; color: var(--accent); }
    .subtitle { color: var(--muted); font-size: .9rem; }
    .mock-badge { background: var(--warn-soft); color: var(--warn); border: 1px solid var(--warn); border-radius: 999px; padding: .2rem .75rem; font-size: .8rem; font-weight: 700; }
    .new-chat { border: 1px solid var(--accent); color: var(--accent); background: transparent; border-radius: 8px; padding: .4rem .9rem; font: inherit; cursor: pointer; }
    .new-chat:disabled { opacity: .5; cursor: not-allowed; }
    .conversation { overflow-y: auto; }
    .welcome { padding: 2rem 1rem 0; text-align: center; color: var(--muted); }
    .welcome h2 { color: var(--text); margin: 0 0 .5rem; }
    @media (max-width: 40rem) { .subtitle { display: none; } .topbar { flex-wrap: wrap; } }
  `,
})
export class App implements OnInit {
  readonly store = inject(ChatStore);
  readonly suggestions = SUGGESTED_QUERIES;

  ngOnInit(): void {
    this.store.init();
  }
}
