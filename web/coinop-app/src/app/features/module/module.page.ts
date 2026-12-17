import { Component, inject, input } from '@angular/core';
import { NavItem } from '../../core/nav';
import { SessionStore } from '../../core/session.store';

/** Placeholder for areas built in later phases. */
@Component({
  selector: 'co-module-page',
  template: `
    <h2 class="page-title">{{ session.label(item()).toUpperCase() }}</h2>
    <p class="text-ink2 mb-6">{{ item().summary }}</p>
    <div class="card max-w-xl">
      <span class="pill pill-idle">Phase {{ item().phase }}</span>
      <p class="mt-3 mb-0 text-ink2">
        Not built yet. The {{ item().plain.toLowerCase() }} module, its schema and its API status endpoint are in place;
        screens arrive in phase {{ item().phase }} of the roadmap.
      </p>
    </div>
  `,
})
export class ModulePage {
  protected readonly session = inject(SessionStore);
  readonly item = input.required<NavItem>();
}
