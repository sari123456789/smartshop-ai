import { ComponentFixture, TestBed } from '@angular/core/testing';
import { product } from '../../../testing/fixtures';
import { ProductCardComponent } from './product-card.component';

function render(inputs: Record<string, unknown>): ComponentFixture<ProductCardComponent> {
  const fixture = TestBed.createComponent(ProductCardComponent);
  for (const [name, value] of Object.entries(inputs)) {
    fixture.componentRef.setInput(name, value);
  }
  fixture.detectChanges();
  return fixture;
}

describe('ProductCardComponent', () => {
  it('renders the product facts returned by the API', () => {
    const element: HTMLElement = render({ product: product({ price: 249.5, availability: 'low_stock' }) }).nativeElement;
    expect(element.textContent).toContain('Cedar High Top');
    expect(element.textContent).toContain('לבן');
    expect(element.textContent).toContain('38');
    expect(element.textContent).toContain('₪249.5');
    expect(element.textContent).toContain('מלאי מוגבל');
    expect(element.querySelector('.badge.alt')).toBeNull();
    expect(element.querySelector('.actions')).toBeNull();
  });

  it('distinguishes a verified preference match from a hard-filter-only result', () => {
    const matched: HTMLElement = render({ product: product({ preferenceMatch: 'matched', matchReason: 'נוחות',
      evidence: [{ preference: 'נוחות', quote: 'נוחות' }], verifiedPreferences: ['נוחות'], unverifiedPreferences: [] }) }).nativeElement;
    expect(matched.querySelector('.match.matched')?.textContent).toContain('נוחות');
    expect(matched.querySelector('.match.unverified')).toBeNull();

    const unverified: HTMLElement = render({ product: product({ preferenceMatch: 'unverified', matchReason: null }) }).nativeElement;
    expect(unverified.querySelector('.match.unverified')?.textContent).toContain('אין בתיאור ראיה להעדפה');
    expect(unverified.querySelector('.match.matched')).toBeNull();

    // חלקי: חלק מההעדפות אומתו - מוצג מה אומת ומה לא.
    const partial: HTMLElement = render({ product: product({
      preferenceMatch: 'partial', matchReason: 'נוחות', verifiedPreferences: ['נוחות'], unverifiedPreferences: ['קלות'],
      evidence: [{ preference: 'נוחות', quote: 'סוליה נוחה' }] }) }).nativeElement;
    expect(partial.querySelector('.match.partial')?.textContent).toContain('קלות: לא אומת');
    expect(partial.querySelector('.match.partial')?.textContent).toContain('סוליה נוחה');
    expect(partial.querySelector('.match.partial')?.textContent).toContain('נוחות');
    expect(partial.querySelector('.match.matched')).toBeNull();

    const noPreference: HTMLElement = render({ product: product() }).nativeElement;
    expect(noPreference.querySelector('.match')).toBeNull();
  });

  it('shows other variants of the same product inside one card', () => {
    const element: HTMLElement = render({ product: product({ otherOptions: [
      { variantId: 9, color: 'שחור', size: '39', price: 279, availability: 'in_stock', difference: 'בצבע שחור במקום הצבע שביקשת' }] }),
      alternative: true }).nativeElement;
    expect(element.querySelector('.options')?.textContent).toContain('שחור');
    expect(element.querySelectorAll('.options li')).toHaveLength(1);
  });

  it('labels alternatives and shows the server-provided difference', () => {
    const element: HTMLElement = render({ product: product({ difference: 'מחיר גבוה ב-₪19 מהתקציב' }), alternative: true }).nativeElement;
    expect(element.querySelector('.badge.alt')?.textContent).toContain('חלופה');
    expect(element.querySelector('.difference')?.textContent).toContain('מחיר גבוה ב-₪19 מהתקציב');
  });

  it('emits position-based actions and disables them while busy', () => {
    const fixture = render({ product: product({ position: 3 }), actionable: true });
    const emitted: number[] = [];
    fixture.componentInstance.details.subscribe((position) => emitted.push(position));
    const buttons = fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>;
    buttons[0].click();
    expect(emitted).toEqual([3]);

    fixture.componentRef.setInput('disabled', true);
    fixture.detectChanges();
    expect(buttons[0].disabled).toBe(true);
  });

  it('renders text as plain text, not HTML', () => {
    const element: HTMLElement = render({ product: product({ name: '<img src=x onerror=alert(1)>' }) }).nativeElement;
    expect(element.querySelector('img')).toBeNull();
    expect(element.textContent).toContain('<img src=x onerror=alert(1)>');
  });
});
