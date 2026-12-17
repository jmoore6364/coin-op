import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Api } from '../api/api';
import { getMe } from '../api/fn/coin-op/get-me';
import { MeResponse } from '../api/models/me-response';
import { NavItem } from './nav';

const ARCADE_KEY = 'coinop.arcadeMode';
const PLAYER_KEY = 'coinop.player';

/** Who is playing, which player (entity) is selected, and whether arcade names are on. */
@Injectable({ providedIn: 'root' })
export class SessionStore {
  private readonly api = inject(Api);

  readonly me = signal<MeResponse | null>(null);
  readonly offline = signal(false);
  readonly arcadeMode = signal(localStorage.getItem(ARCADE_KEY) !== 'false');
  readonly activeEntityId = signal<string | null>(localStorage.getItem(PLAYER_KEY));

  readonly entities = computed(() => this.me()?.entities ?? []);
  readonly activeEntity = computed(() => {
    const all = this.entities();
    return all.find((e) => e.id === this.activeEntityId()) ?? all[0] ?? null;
  });

  constructor() {
    effect(() => localStorage.setItem(ARCADE_KEY, String(this.arcadeMode())));
    effect(() => {
      const id = this.activeEntity()?.id;
      if (id) localStorage.setItem(PLAYER_KEY, id);
    });
  }

  async load(): Promise<void> {
    try {
      this.me.set(await this.api.invoke(getMe));
      this.offline.set(false);
    } catch {
      this.offline.set(true);
    }
  }

  selectPlayer(id: string): void {
    this.activeEntityId.set(id);
  }

  label(item: Pick<NavItem, 'plain' | 'arcade'>): string {
    return this.arcadeMode() ? item.arcade : item.plain;
  }
}
