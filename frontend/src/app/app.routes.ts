import { Routes } from '@angular/router';
import { CatalogPageComponent } from './pages/catalog-page.component';
import { ChatPageComponent } from './pages/chat-page.component';

/** שני עמודים בלבד. השרת מגיש index.html גם ל-/catalog (רענון או קישור ישיר). */
export const routes: Routes = [
  { path: '', component: ChatPageComponent, title: 'SmartShop AI' },
  { path: 'catalog', component: CatalogPageComponent, title: 'קטלוג המוצרים - SmartShop AI' },
  { path: '**', redirectTo: '' },
];
