import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Api } from '../api/api';
import { getMe } from '../api/fn/coin-op/get-me';
import { getPreferences } from '../api/fn/coin-op/get-preferences';
import { updatePreferences } from '../api/fn/coin-op/update-preferences';
import { MeResponse } from '../api/models/me-response';
import { Label, pickLabel, Term, TERMS } from './labels';

const ARCADE_KEY = 'coinop.arcadeMode';
const PLAYER_KEY = 'coinop.player';

/** Who is playing, which player (entity) is selected, and whether arcade names are on. */
@Injectable({ providedIn: 'root' })
export class SessionStore {
  private readonly api = inject(Api);

  readonly me = signal<MeResponse | null>(null);
  readonly offline = signal(false);
  /**
   * Arcade names on or off (#35). The server keeps the choice per user; this browser's copy only avoids a flash of the
   * wrong labels before the server answers. Change it with setArcadeMode so the choice is saved.
   */
  readonly arcadeMode = signal(localStorage.getItem(ARCADE_KEY) !== 'false');
  /** Why the last arcade-mode change was not saved, if it was not. */
  readonly preferenceError = signal<string | null>(null);
  readonly activeEntityId = signal<string | null>(localStorage.getItem(PLAYER_KEY));

  readonly entities = computed(() => this.me()?.entities ?? []);
  readonly activeEntity = computed(() => {
    const all = this.entities();
    return all.find((e) => e.id === this.activeEntityId()) ?? all[0] ?? null;
  });

  /** Bumped by every change of arcade mode, so a slower answer never undoes a newer choice. */
  private arcadeVersion = 0;

  constructor() {
    effect(() => localStorage.setItem(ARCADE_KEY, String(this.arcadeMode())));
    effect(() => {
      const id = this.activeEntity()?.id;
      if (id) localStorage.setItem(PLAYER_KEY, id);
    });
  }

  async load(): Promise<void> {
    void this.loadPreferences();
    try {
      this.me.set(await this.api.invoke(getMe));
      this.offline.set(false);
    } catch {
      this.offline.set(true);
    }
  }

  private async loadPreferences(): Promise<void> {
    const version = this.arcadeVersion;
    try {
      const prefs = await this.api.invoke(getPreferences);
      // The user flipped the switch while this was on its way: their choice wins.
      if (version === this.arcadeVersion) this.arcadeMode.set(prefs.arcadeMode);
    } catch {
      // Offline: keep this browser's copy. The offline banner already says the API is not reachable.
    }
  }

  /** Turns arcade names on or off and saves the choice for this user. */
  async setArcadeMode(on: boolean): Promise<void> {
    const version = ++this.arcadeVersion;
    this.arcadeMode.set(on);
    this.preferenceError.set(null);
    try {
      const saved = await this.api.invoke(updatePreferences, { body: { arcadeMode: on } });
      if (version === this.arcadeVersion) this.arcadeMode.set(saved.arcadeMode);
    } catch {
      if (version === this.arcadeVersion) this.preferenceError.set('Could not save the arcade mode choice. It applies until you reload.');
    }
  }

  selectPlayer(id: string): void {
    this.activeEntityId.set(id);
  }

  /** An area's or a word's name in the current mode: "Lives" or "Subscriptions". */
  label(item: Label): string {
    return pickLabel(item, this.arcadeMode());
  }

  /** A shared word (see TERMS in labels.ts) in the current mode: "player" or "entity". */
  term(key: Term): string {
    return this.label(TERMS[key]);
  }
}
