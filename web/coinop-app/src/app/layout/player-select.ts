import { Component, inject } from '@angular/core';
import { CdkMenu, CdkMenuItemRadio, CdkMenuTrigger } from '@angular/cdk/menu';
import { SessionStore } from '../core/session.store';

/** Switches between entities (a business, Personal). Money never mixes between them. */
@Component({
  selector: 'co-player-select',
  imports: [CdkMenuTrigger, CdkMenu, CdkMenuItemRadio],
  template: `
    @let active = session.activeEntity();
    <button
      type="button"
      class="w-full text-left bg-surface border-2 border-line px-3 py-2.5 text-xs text-ink2 hover:border-cyan cursor-pointer"
      [cdkMenuTriggerFor]="menu"
      [disabled]="!active"
      aria-label="Switch player (business or personal)"
    >
      <span class="block font-pixel text-[10px] leading-relaxed text-ink mb-1">
        {{ session.arcadeMode() ? (active?.playerLabel ?? 'INSERT COIN') : 'Books' }}
      </span>
      {{ active?.name ?? (session.offline() ? 'API offline' : 'Loading…') }}
      @if (active) { <span class="text-ink3"> · {{ active.kind }}</span> }
      <span aria-hidden="true" class="float-right text-ink3">▾</span>
    </button>

    <ng-template #menu>
      <div cdkMenu class="min-w-52 bg-surface2 border-2 border-line py-1 shadow-[3px_3px_0_var(--color-pink)]">
        @for (e of session.entities(); track e.id) {
          <button
            type="button"
            cdkMenuItemRadio
            [cdkMenuItemChecked]="e.id === active?.id"
            (cdkMenuItemTriggered)="session.selectPlayer(e.id)"
            class="flex w-full items-center gap-3 px-3 py-2 text-left text-sm text-ink hover:bg-surface focus:bg-surface cursor-pointer"
          >
            <span class="font-pixel text-[9px] text-gold w-16">{{ e.playerLabel }}</span>
            <span class="flex-1">{{ e.name }}</span>
            @if (e.id === active?.id) { <span class="text-cyan" aria-hidden="true">●</span> }
          </button>
        }
      </div>
    </ng-template>
  `,
})
export class PlayerSelect {
  protected readonly session = inject(SessionStore);
}
