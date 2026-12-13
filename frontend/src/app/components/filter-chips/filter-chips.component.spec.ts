import { TestBed } from '@angular/core/testing';
import { FilterChipsComponent } from './filter-chips.component';

describe('FilterChipsComponent', () => {
  it('renders hard filters and soft preferences in separate groups', () => {
    const fixture = TestBed.createComponent(FilterChipsComponent);
    fixture.componentRef.setInput('chips', [
      { key: 'size', label: 'מידה', value: '38', kind: 'filter' },
      { key: 'maxPrice', label: 'עד מחיר', value: '₪300', kind: 'filter' },
      { key: 'preference.feature', label: 'תכונה', value: 'נוחות להליכה', kind: 'preference' },
    ]);
    fixture.detectChanges();
    const element: HTMLElement = fixture.nativeElement;
    expect([...element.querySelectorAll('.chip.filter')].map((chip) => chip.textContent?.trim())).toEqual(['מידה: 38', 'עד מחיר: ₪300']);
    expect(element.querySelector('.chip.preference')?.textContent).toContain('נוחות להליכה');
  });

  it('renders nothing without chips', () => {
    const fixture = TestBed.createComponent(FilterChipsComponent);
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).querySelector('section')).toBeNull();
  });
});
