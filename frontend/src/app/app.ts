import { ChangeDetectionStrategy, Component, OnInit, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { ChatStore } from './state/chat.store';

export { SUGGESTED_QUERIES } from './pages/chat-page.component';

/**
 * מעטפת האפליקציה: כותרת, ניווט בין הצ'אט לקטלוג, ו-router-outlet.
 * ChatStore מאותחל כאן פעם אחת (ולא בעמוד הצ'אט), כך שהשיחה נשמרת בכל מעבר בין העמודים.
 */
@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="shell">
      <header class="topbar">
        <div class="brand">
          <h1>SmartShop AI</h1>
          <span class="subtitle">עוזר קניות חכם</span>
        </div>
        <nav class="nav" aria-label="ניווט ראשי">
          <a routerLink="/" routerLinkActive="active" [routerLinkActiveOptions]="{ exact: true }" ariaCurrentWhenActive="page">צ'אט</a>
          <a routerLink="/catalog" routerLinkActive="active" ariaCurrentWhenActive="page">קטלוג</a>
        </nav>
        @if (store.isMock()) {
          <span class="mock-badge" role="status" title="התשובות נוצרות על ידי מודל בדיקה דטרמיניסטי, לא על ידי Gemini">
            מצב בדיקה (Mock) – לא Gemini
          </span>
        }
        <button type="button" class="new-chat" (click)="store.startNewConversation()" [disabled]="store.loading()">
          שיחה חדשה
        </button>
      </header>

      <router-outlet />
    </div>
  `,
  styles: `
    .shell { display: grid; grid-template-rows: auto 1fr; height: 100dvh; max-width: 72rem; margin: 0 auto; background: var(--bg); }
    .shell > :last-child { min-height: 0; }
    .topbar { display: flex; align-items: center; gap: 1rem; padding: .75rem 1rem; border-bottom: 1px solid var(--border); background: var(--surface); }
    .brand { display: flex; align-items: baseline; gap: .5rem; flex: 1; }
    h1 { margin: 0; font-size: 1.25rem; color: var(--accent); }
    .subtitle { color: var(--muted); font-size: .9rem; }
    .nav { display: flex; gap: .25rem; }
    .nav a { color: var(--text); text-decoration: none; padding: .35rem .8rem; border-radius: 8px; }
    .nav a.active { background: var(--accent-soft); color: var(--accent); font-weight: 700; }
    .mock-badge { background: var(--warn-soft); color: var(--warn); border: 1px solid var(--warn); border-radius: 999px; padding: .2rem .75rem; font-size: .8rem; font-weight: 700; }
    .new-chat { border: 1px solid var(--accent); color: var(--accent); background: transparent; border-radius: 8px; padding: .4rem .9rem; font: inherit; cursor: pointer; }
    .new-chat:disabled { opacity: .5; cursor: not-allowed; }
    @media (max-width: 40rem) { .subtitle { display: none; } .topbar { flex-wrap: wrap; } }
  `,
})
export class App implements OnInit {
  readonly store = inject(ChatStore);

  ngOnInit(): void {
    this.store.init();
  }
}
