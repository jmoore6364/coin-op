import { Routes } from '@angular/router';
import { NAV } from './core/nav';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'home' },
  { path: 'home', loadComponent: () => import('./features/home/home.page').then((m) => m.HomePage) },
  { path: 'lives', loadComponent: () => import('./features/lives/lives.page').then((m) => m.LivesPage) },
  { path: 'coins', loadComponent: () => import('./features/coins/coins.page').then((m) => m.CoinsPage) },
  { path: 'receipts', loadComponent: () => import('./features/receipts/receipts.page').then((m) => m.ReceiptsPage) },
  { path: 'inventory', loadComponent: () => import('./features/inventory/inventory.page').then((m) => m.InventoryPage) },
  { path: 'review', loadComponent: () => import('./features/review/review.page').then((m) => m.ReviewPage) },
  { path: 'levels', loadComponent: () => import('./features/levels/levels.page').then((m) => m.LevelsPage) },
  { path: 'worlds', loadComponent: () => import('./features/worlds/worlds.page').then((m) => m.WorldsPage) },
  { path: 'payroll', loadComponent: () => import('./features/payroll/payroll.page').then((m) => m.PayrollPage) },
  { path: 'settings', loadComponent: () => import('./features/settings/settings.page').then((m) => m.SettingsPage) },
  // Areas not built yet show a placeholder.
  ...NAV.filter((n) => !['home', 'lives', 'coins', 'receipts', 'inventory', 'review', 'levels', 'worlds', 'payroll'].includes(n.path)).map((item) => ({
    path: item.path,
    data: { item },
    loadComponent: () => import('./features/module/module.page').then((m) => m.ModulePage),
  })),
  { path: '**', redirectTo: 'home' },
];
