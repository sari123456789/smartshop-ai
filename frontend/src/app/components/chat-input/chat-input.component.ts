import { ChangeDetectionStrategy, Component, computed, input, model, output } from '@angular/core';
import { MAX_MESSAGE_CHARS } from '../../models/api.models';

@Component({
  selector: 'app-chat-input',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (suggestions().length > 0) {
      <ul class="suggestions" aria-label="דוגמאות לשאלות">
        @for (suggestion of suggestions(); track suggestion) {
          <li><button type="button" class="suggestion" [disabled]="busy()" (click)="submit(suggestion)">{{ suggestion }}</button></li>
        }
      </ul>
    }
    <form class="composer" (submit)="$event.preventDefault(); submit(text())">
      <label class="visually-hidden" for="chat-message">הודעה לעוזר הקניות</label>
      <textarea id="chat-message" rows="2" [value]="text()" (input)="text.set($any($event.target).value)"
                (keydown.enter)="onEnter($any($event))" [attr.maxlength]="maxChars"
                placeholder="למשל: נעליים לבנות במידה 38 עד 300 שקל" aria-describedby="chat-hint"></textarea>
      <button type="submit" class="send" [disabled]="!canSend()" [attr.aria-busy]="busy()">
        {{ busy() ? 'שולח…' : 'שליחה' }}
      </button>
      <span id="chat-hint" class="hint">Enter לשליחה · Shift+Enter לשורה חדשה · {{ text().length }}/{{ maxChars }}</span>
    </form>
  `,
  styles: `
    .suggestions { list-style: none; margin: 0; padding: 0 1rem .5rem; display: flex; flex-wrap: wrap; gap: .5rem; }
    .suggestion { border: 1px solid var(--border); background: var(--surface); border-radius: 999px; padding: .35rem .8rem; cursor: pointer; font: inherit; font-size: .9rem; }
    .composer { display: grid; grid-template-columns: 1fr auto; gap: .5rem; padding: .75rem 1rem 1rem; border-top: 1px solid var(--border); background: var(--surface); }
    textarea { resize: none; font: inherit; padding: .6rem .8rem; border: 1px solid var(--border); border-radius: 10px; background: var(--bg); color: inherit; }
    .send { padding: 0 1.25rem; border: none; border-radius: 10px; background: var(--accent); color: #fff; font: inherit; font-weight: 600; cursor: pointer; }
    .send:disabled, .suggestion:disabled { opacity: .5; cursor: not-allowed; }
    .hint { grid-column: 1 / -1; font-size: .75rem; color: var(--muted); }
  `,
})
export class ChatInputComponent {
  readonly maxChars = MAX_MESSAGE_CHARS;
  readonly text = model('');
  readonly busy = input(false);
  readonly suggestions = input<string[]>([]);
  readonly send = output<string>();

  readonly canSend = computed(() => !this.busy() && this.text().trim().length > 0 && this.text().length <= this.maxChars);

  submit(value: string): void {
    // Duplicate-submission guard at the UI level; the store guards again.
    if (this.busy() || !value.trim() || value.length > this.maxChars) {
      return;
    }
    this.send.emit(value);
  }

  onEnter(event: KeyboardEvent): void {
    if (event.shiftKey || event.isComposing) {
      return;
    }
    event.preventDefault();
    this.submit(this.text());
  }
}
