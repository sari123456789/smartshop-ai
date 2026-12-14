import { ChangeDetectionStrategy, Component, ElementRef, effect, input, output, viewChild } from '@angular/core';
import { ChatEntry } from '../../models/chat.models';
import { ProductCardComponent } from '../product-card/product-card.component';

@Component({
  selector: 'app-message-list',
  imports: [ProductCardComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <ol class="messages" aria-live="polite" aria-label="היסטוריית השיחה">
      @for (entry of entries(); track entry.id) {
        <li class="message" [class]="'message ' + entry.role" [class.error]="entry.isError"
            [attr.data-response-type]="entry.responseType ?? null">
          <!-- Text is interpolated (escaped), never bound as HTML. -->
          @if (entry.responseType === 'clarification') {
            <p class="bubble clarification"><span class="tag">שאלת הבהרה</span>{{ entry.text }}</p>
          } @else {
            <p class="bubble" [attr.role]="entry.isError ? 'alert' : null">{{ entry.text }}</p>
          }

          @if (entry.products.length > 0) {
            <section class="results" aria-label="מוצרים תואמים">
              <ul class="grid">
                @for (product of entry.products; track product.variantId) {
                  <li><app-product-card [product]="product" [actionable]="!!entry.actionable" [disabled]="busy()"
                        (details)="details.emit($event)" (availability)="availability.emit($event)" /></li>
                }
              </ul>
            </section>
          }

          @if (entry.alternatives.length > 0) {
            <section class="results alternatives" aria-labelledby="alt-{{ entry.id }}">
              <h2 id="alt-{{ entry.id }}">חלופות קרובות – אינן תואמות בדיוק לכל הדרישות</h2>
              <ul class="grid">
                @for (product of entry.alternatives; track product.variantId) {
                  <li><app-product-card [product]="product" [alternative]="true" [actionable]="!!entry.actionable" [disabled]="busy()"
                        (details)="details.emit($event)" (availability)="availability.emit($event)" /></li>
                }
              </ul>
            </section>
          }

          <!-- עובדות העימוד מ-C#, בנפרד מהניסוח השיחתי -->
          @if (entry.summary; as summary) {
            <div class="summary">
              <span>הוצגו {{ summary.shown }} מתוך {{ summary.total }} מוצרים מתאימים</span>
              @if (summary.hasMore && entry.actionable) {
                <button type="button" class="more" [disabled]="busy()" (click)="more.emit()">הצג עוד</button>
              } @else if (!summary.hasMore) {
                <span class="done">· אין תוצאות נוספות</span>
              }
            </div>
          } @else if (entry.responseType === 'no_matches') {
            <p class="empty">לא נמצאו מוצרים. אפשר לשנות מידה, צבע או תקציב.</p>
          }
        </li>
      }
      @if (busy()) {
        <li class="message assistant loading" role="status">
          <span class="dots" aria-hidden="true"><i></i><i></i><i></i></span> העוזר מחפש בקטלוג…
        </li>
      }
    </ol>
    <div #end></div>
  `,
  styles: `
    .messages { list-style: none; margin: 0; padding: 1rem; display: flex; flex-direction: column; gap: 1rem; }
    .message { display: flex; flex-direction: column; gap: .75rem; }
    .bubble { margin: 0; padding: .7rem 1rem; border-radius: 14px; max-width: min(42rem, 90%); white-space: pre-wrap; line-height: 1.5; }
    .user .bubble { align-self: flex-start; background: var(--accent); color: #fff; }
    .assistant .bubble { align-self: flex-end; background: var(--surface); border: 1px solid var(--border); }
    .system .bubble, .error .bubble { align-self: center; background: var(--danger-soft); color: var(--danger); }
    .clarification { border-color: var(--warn) !important; }
    .tag { display: block; font-size: .75rem; font-weight: 700; color: var(--warn); margin-bottom: .2rem; }
    .grid { list-style: none; margin: 0; padding: 0; display: grid; gap: .75rem; grid-template-columns: repeat(auto-fill, minmax(15rem, 1fr)); }
    .alternatives h2 { font-size: .95rem; color: var(--alt); margin: 0 0 .5rem; }
    .summary { display: flex; gap: .5rem; align-items: center; align-self: flex-end; font-size: .85rem; color: var(--muted); }
    .summary .more { border: 1px solid var(--accent); color: var(--accent); background: transparent; border-radius: 999px; padding: .2rem .8rem; cursor: pointer; }
    .empty { margin: 0; color: var(--muted); font-style: italic; align-self: flex-end; }
    .loading { align-self: flex-end; color: var(--muted); flex-direction: row; align-items: center; }
    .dots { display: inline-flex; gap: .2rem; } .dots i { width: .4rem; height: .4rem; border-radius: 50%; background: var(--muted); animation: blink 1s infinite; }
    .dots i:nth-child(2) { animation-delay: .2s; } .dots i:nth-child(3) { animation-delay: .4s; }
    @keyframes blink { 50% { opacity: .2; } }
    @media (prefers-reduced-motion: reduce) { .dots i { animation: none; } }
  `,
})
export class MessageListComponent {
  readonly entries = input<ChatEntry[]>([]);
  readonly busy = input(false);
  readonly details = output<number>();
  readonly availability = output<number>();
  readonly more = output<void>();
  private readonly end = viewChild<ElementRef<HTMLElement>>('end');

  constructor() {
    effect(() => {
      this.entries();
      this.busy();
      const end = this.end()?.nativeElement;
      queueMicrotask(() => end?.scrollIntoView?.({ behavior: 'smooth', block: 'end' }));
    });
  }
}
