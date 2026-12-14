import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { Availability, ProductCard } from '../../models/api.models';

const AVAILABILITY_LABELS: Record<Availability, string> = {
  in_stock: 'במלאי',
  low_stock: 'מלאי מוגבל',
  out_of_stock: 'אזל מהמלאי',
};

/** Displays one product exactly as returned by the C# API (no derived facts). */
@Component({
  selector: 'app-product-card',
  imports: [DecimalPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <article class="card" [class.alternative]="alternative()" [attr.aria-label]="product().name">
      <header class="card-header">
        <span class="position" aria-hidden="true">{{ product().position }}</span>
        <h3>{{ product().name }}</h3>
        @if (alternative()) {
          <span class="badge alt">חלופה</span>
        }
      </header>
      <p class="description">{{ product().description }}</p>
      <dl class="facts">
        <div><dt>קטגוריה</dt><dd>{{ product().category }}</dd></div>
        <div>
          <dt>צבע</dt>
          <dd><span class="swatch" [style.background-color]="product().colorHex" aria-hidden="true"></span>{{ product().color }}</dd>
        </div>
        <div><dt>מידה</dt><dd>{{ product().size }}</dd></div>
        <div><dt>מחיר</dt><dd class="price">₪{{ product().price | number: '1.0-2' }}</dd></div>
      </dl>
      <p class="availability" [class]="'availability ' + product().availability">{{ availabilityLabel() }}</p>
      @if (product().preferenceMatch === 'matched' || product().preferenceMatch === 'partial') {
        <!-- לכל העדפה בנפרד: מה אומת ובאיזה ציטוט מהקטלוג, ומה לא אומת -->
        <ul class="match" [class.matched]="product().preferenceMatch === 'matched'" [class.partial]="product().preferenceMatch === 'partial'">
          @for (item of product().evidence ?? []; track item.preference) {
            <li><strong>{{ item.preference }}:</strong> „{{ item.quote }}”</li>
          }
          @for (preference of product().unverifiedPreferences ?? []; track preference) {
            <li class="missing"><strong>{{ preference }}:</strong> לא אומת בתיאור המוצר</li>
          }
        </ul>
      } @else if (product().preferenceMatch === 'unverified') {
        <p class="match unverified">עומד במסננים, אך אין בתיאור ראיה להעדפה</p>
      }
      @if (product().difference) {
        <p class="difference"><strong>הבדל מהבקשה:</strong> {{ product().difference }}</p>
      }
      @if (product().otherOptions?.length) {
        <!-- וריאנטים נוספים של אותו מוצר: כרטיס אחד למוצר, בלי כפילויות -->
        <div class="options">
          <strong>אפשרויות נוספות:</strong>
          <ul>
            @for (option of product().otherOptions; track option.variantId) {
              <li>{{ option.color }} · מידה {{ option.size }} · ₪{{ option.price | number: '1.0-2' }}@if (option.difference) { · {{ option.difference }} }</li>
            }
          </ul>
        </div>
      }
      @if (actionable()) {
        <div class="actions">
          <button type="button" [disabled]="disabled()" (click)="details.emit(product().position)"
                  [attr.aria-label]="'פרטים על ' + product().name">פרטים</button>
          <button type="button" [disabled]="disabled()" (click)="availability.emit(product().position)"
                  [attr.aria-label]="'בדיקת מלאי עבור ' + product().name">בדיקת מלאי</button>
        </div>
      }
    </article>
  `,
  styles: `
    .card { display: flex; flex-direction: column; gap: .5rem; padding: 1rem; border: 1px solid var(--border); border-radius: 12px; background: var(--surface); height: 100%; }
    .card.alternative { border-style: dashed; border-color: var(--alt); }
    .card-header { display: flex; align-items: center; gap: .5rem; }
    h3 { margin: 0; font-size: 1.05rem; flex: 1; }
    .position { min-width: 1.6rem; height: 1.6rem; border-radius: 50%; background: var(--accent-soft); color: var(--accent); display: grid; place-items: center; font-size: .85rem; font-weight: 600; }
    .badge.alt { background: var(--alt-soft); color: var(--alt); border-radius: 999px; padding: .1rem .6rem; font-size: .8rem; font-weight: 600; }
    .description { margin: 0; color: var(--muted); font-size: .9rem; }
    .facts { display: grid; grid-template-columns: 1fr 1fr; gap: .25rem .75rem; margin: 0; }
    .facts div { display: flex; gap: .35rem; font-size: .9rem; }
    dt { color: var(--muted); } dt::after { content: ':'; } dd { margin: 0; display: flex; align-items: center; gap: .3rem; }
    .swatch { width: .8rem; height: .8rem; border-radius: 50%; border: 1px solid var(--border); }
    .price { font-weight: 700; }
    .availability { margin: 0; font-size: .85rem; font-weight: 600; }
    .in_stock { color: var(--ok); } .low_stock { color: var(--warn); } .out_of_stock { color: var(--danger); }
    .difference { margin: 0; font-size: .85rem; color: var(--alt); }
    .match { margin: 0; font-size: .85rem; border-radius: 8px; padding: .3rem .5rem; }
    .match.matched { background: var(--accent-soft); color: var(--accent); }
    .match.unverified { color: var(--muted); border: 1px dashed var(--border); }
    .match.partial { color: var(--alt); border: 1px dashed var(--alt); }
    ul.match { list-style: none; display: flex; flex-direction: column; gap: .15rem; }
    .match .missing { color: var(--muted); }
    .options { font-size: .8rem; color: var(--muted); }
    .options ul { margin: .2rem 0 0; padding-inline-start: 1rem; }
    .actions { display: flex; gap: .5rem; margin-top: auto; }
  `,
})
export class ProductCardComponent {
  readonly product = input.required<ProductCard>();
  readonly alternative = input(false);
  readonly actionable = input(false);
  readonly disabled = input(false);
  readonly details = output<number>();
  readonly availability = output<number>();

  readonly availabilityLabel = computed(() => AVAILABILITY_LABELS[this.product().availability] ?? this.product().availability);
}
