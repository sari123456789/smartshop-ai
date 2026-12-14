import { TestBed } from '@angular/core/testing';
import { product } from '../../../testing/fixtures';
import { ChatEntry } from '../../models/chat.models';
import { MessageListComponent } from './message-list.component';

const entry = (overrides: Partial<ChatEntry>): ChatEntry => ({ id: 1, role: 'assistant', text: '', products: [], alternatives: [], ...overrides });

function render(entries: ChatEntry[], busy = false): HTMLElement {
  const fixture = TestBed.createComponent(MessageListComponent);
  fixture.componentRef.setInput('entries', entries);
  fixture.componentRef.setInput('busy', busy);
  fixture.detectChanges();
  return fixture.nativeElement;
}

describe('MessageListComponent', () => {
  it('renders user and assistant messages as escaped text', () => {
    const element = render([
      entry({ id: 1, role: 'user', text: '<b>נעליים</b>' }),
      entry({ id: 2, text: 'מצאתי', products: [product()], responseType: 'recommendations' }),
    ]);
    expect(element.querySelector('b')).toBeNull();
    expect(element.textContent).toContain('<b>נעליים</b>');
    expect(element.querySelectorAll('app-product-card')).toHaveLength(1);
  });

  it('separates alternatives from exact matches with an explicit heading', () => {
    const element = render([entry({ responseType: 'alternatives', alternatives: [product({ difference: 'בצבע שחור במקום הצבע שביקשת' })] })]);
    expect(element.querySelector('.results.alternatives h2')?.textContent).toContain('חלופות קרובות');
    expect(element.querySelector('.badge.alt')).not.toBeNull();
  });

  it('shows the pagination facts separately and offers "more" only on the latest list', () => {
    const element = render([
      entry({ id: 1, responseType: 'recommendations', products: [product()], summary: { shown: 5, total: 12, hasMore: true }, actionable: false }),
      entry({ id: 2, responseType: 'recommendations', products: [product()], summary: { shown: 10, total: 12, hasMore: true }, actionable: true }),
    ]);
    const summaries = element.querySelectorAll('.summary');
    expect(summaries[1].textContent).toContain('הוצגו 10 מתוך 12');
    expect(summaries[0].querySelector('.more')).toBeNull();
    expect(summaries[1].querySelector('.more')).not.toBeNull();
  });

  it('reports exhausted results instead of an empty-results line', () => {
    const element = render([entry({ responseType: 'no_matches', summary: { shown: 12, total: 12, hasMore: false } })]);
    expect(element.querySelector('.summary')?.textContent).toContain('אין תוצאות נוספות');
    expect(element.querySelector('.empty')).toBeNull();
  });

  it('highlights clarification questions and empty results', () => {
    const element = render([
      entry({ id: 1, responseType: 'clarification', text: 'איזה סוג מוצר?' }),
      entry({ id: 2, responseType: 'no_matches', text: 'לא נמצאו מוצרים' }),
    ]);
    expect(element.querySelector('.clarification')?.textContent).toContain('שאלת הבהרה');
    expect(element.querySelector('.empty')).not.toBeNull();
  });

  it('shows a loading indicator and error entries as alerts', () => {
    const element = render([entry({ role: 'system', isError: true, text: 'שגיאה' })], true);
    expect(element.querySelector('[role="status"]')?.textContent).toContain('מחפש');
    expect(element.querySelector('[role="alert"]')?.textContent).toContain('שגיאה');
  });
});
