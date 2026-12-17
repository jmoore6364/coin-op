import { Routes } from '@angular/router';
import { NAV } from './core/nav';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'home' },
  { path: 'home', loadComponent: () => import('./features/home/home.page').then((m) => m.HomePage) },
  ...NAV.filter((n) => n.path !== 'home').map((item) => ({
    path: item.path,
    data: { item },
    loadComponent: () => import('./features/module/module.page').then((m) => m.ModulePage),
  })),
  { path: '**', redirectTo: 'home' },
];
