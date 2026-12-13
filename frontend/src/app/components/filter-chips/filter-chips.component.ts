import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { Chip } from '../../models/chat.models';

/** Read-only view of the approved state held by the server. */
@Component({
  selector: 'app-filter-chips',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (chips().length > 0) {
      <section class="chips" aria-label="מצב החיפוש">
        @if (filters().length > 0) {
          <div class="group">
            <span class="group-label" id="hard-filters">מסננים</span>
            <ul aria-labelledby="hard-filters">
              @for (chip of filters(); track chip.key) {
                <li class="chip filter">{{ chip.label }}: {{ chip.value }}</li>
              }
            </ul>
          </div>
        }
        @if (preferences().length > 0) {
          <div class="group">
            <span class="group-label" id="soft-preferences" title="משפיעות רק על סדר התוצאות">העדפות</span>
            <ul aria-labelledby="soft-preferences">
              @for (chip of preferences(); track chip.key) {
                <li class="chip preference">{{ chip.label }}: {{ chip.value }}</li>
              }
            </ul>
          </div>
        }
      </section>
    }
  `,
  styles: `
    .chips { display: flex; flex-wrap: wrap; gap: .5rem 1.25rem; padding: .5rem 1rem; border-bottom: 1px solid var(--border); background: var(--surface); }
    .group { display: flex; align-items: center; gap: .5rem; flex-wrap: wrap; }
    .group-label { font-size: .8rem; color: var(--muted); }
    ul { display: flex; flex-wrap: wrap; gap: .35rem; list-style: none; margin: 0; padding: 0; }
    .chip { border-radius: 999px; padding: .15rem .7rem; font-size: .85rem; }
    .filter { background: var(--accent-soft); color: var(--accent); }
    .preference { background: var(--pref-soft); color: var(--pref); border: 1px dashed var(--pref); }
  `,
})
export class FilterChipsComponent {
  readonly chips = input<Chip[]>([]);
  readonly filters = computed(() => this.chips().filter((chip) => chip.kind === 'filter'));
  readonly preferences = computed(() => this.chips().filter((chip) => chip.kind === 'preference'));
}
