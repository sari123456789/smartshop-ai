import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { ChatInputComponent } from '../components/chat-input/chat-input.component';
import { FilterChipsComponent } from '../components/filter-chips/filter-chips.component';
import { MessageListComponent } from '../components/message-list/message-list.component';
import { ChatStore } from '../state/chat.store';

export const SUGGESTED_QUERIES = [
  'אני מחפשת נעליים לבנות במידה 38 עד 300 שקל',
  'נעליים נוחות להליכה במידה 38 עד 300 שקל',
  'חצאית אלגנטית לעבודה',
  'מעיל לחורף לנשים',
];

/**
 * עמוד הצ'אט. כל המצב (הודעות, מסננים, סשן) נמצא ב-ChatStore, שהוא Singleton ברמת האפליקציה -
 * ולכן מעבר לעמוד הקטלוג וחזרה לא מוחק את השיחה: הקומפוננטה נבנית מחדש, המצב נשאר.
 */
@Component({
  selector: 'app-chat-page',
  imports: [ChatInputComponent, FilterChipsComponent, MessageListComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <app-filter-chips [chips]="store.chips()" />

    <main class="conversation" tabindex="-1">
      @if (!store.hasConversation()) {
        <section class="welcome">
          <h2>במה אפשר לעזור?</h2>
          <p>תארו מה אתם מחפשים: סוג מוצר, צבע, מידה, תקציב, ואפילו סגנון כמו "נוח להליכה" או "אלגנטי".</p>
        </section>
      }
      <app-message-list [entries]="store.entries()" [busy]="store.loading()"
                        (details)="store.requestDetails($event)" (availability)="store.requestAvailability($event)"
                        (more)="store.requestMore()" />
    </main>

    <footer>
      <app-chat-input [(text)]="store.draft" [busy]="store.loading()"
                      [suggestions]="store.hasConversation() ? [] : suggestions"
                      (send)="store.send($event)" />
    </footer>
  `,
  styles: `
    :host { display: grid; grid-template-rows: auto 1fr auto; min-height: 0; }
    .conversation { overflow-y: auto; }
    .welcome { padding: 2rem 1rem 0; text-align: center; color: var(--muted); }
    .welcome h2 { color: var(--text); margin: 0 0 .5rem; }
  `,
})
export class ChatPageComponent {
  readonly store = inject(ChatStore);
  readonly suggestions = SUGGESTED_QUERIES;
}
