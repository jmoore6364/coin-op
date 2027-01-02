import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api } from '../../api/api';
import { listDeadlines } from '../../api/fn/deadlines/list-deadlines';
import { listReceipts } from '../../api/fn/documents/list-receipts';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { getReceiptToDo } from '../../api/fn/ledger/get-receipt-to-do';
import { getLivesAtRisk } from '../../api/fn/subscriptions/get-lives-at-risk';
import { getRenewalCalendar } from '../../api/fn/clients/get-renewal-calendar';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { AtRiskLife } from '../../api/models/at-risk-life';
import { ClientProgressResponse } from '../../api/models/client-progress-response';
import { DeadlineResponse } from '../../api/models/deadline-response';
import { ReceiptResponse } from '../../api/models/receipt-response';
import { ReceiptToDoResponse } from '../../api/models/receipt-to-do-response';
import { RenewalCalendarResponse } from '../../api/models/renewal-calendar-response';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatCents } from '../lives/money';
import {
  NeedsYouFailure,
  NeedsYouItem,
  NeedsYouPlayer,
  NeedsYouSource,
  SOURCES,
  WEEK_DAYS,
  failureNotes,
  fromChargesWaiting,
  fromContractsEnding,
  fromDeadlines,
  fromDocuments,
  fromDocumentsToReview,
  fromLives,
  fromOverduePayments,
  fromReceipts,
  sortItems,
} from './needs-you';

/**
 * What is asked of each player: one call per area, for receipts also the ledger's to-do list (charges still waiting for a
 * receipt), and for Worlds also the renewal calendar (contracts ending). Both receipt calls show under Receipts, both
 * Worlds calls under Worlds. The review queue's count comes from Inventory's list, so it is not asked on its own.
 */
type Ask = Exclude<NeedsYouSource, 'review'> | 'charges' | 'renewals';
const ASKS: readonly Ask[] = [...SOURCES, 'charges', 'renewals'];
const sourceOf = (ask: Ask): NeedsYouSource => (ask === 'charges' ? 'receipts' : ask === 'renewals' ? 'worlds' : ask);

/** One source's answer for one player, kept raw so labels follow the arcade switch. */
type Loaded =
  | { player: NeedsYouPlayer; source: 'levels'; data: DeadlineResponse[] }
  | { player: NeedsYouPlayer; source: 'inventory'; data: VaultDocumentResponse[] }
  | { player: NeedsYouPlayer; source: 'lives'; data: AtRiskLife[] }
  | { player: NeedsYouPlayer; source: 'receipts'; data: ReceiptResponse[] }
  | { player: NeedsYouPlayer; source: 'charges'; data: ReceiptToDoResponse }
  | { player: NeedsYouPlayer; source: 'worlds'; data: ClientProgressResponse[] }
  | { player: NeedsYouPlayer; source: 'renewals'; data: RenewalCalendarResponse };

/**
 * Home (#34): what needs the owner this week, across every player, each item labelled with its player. Each module is
 * asked on its own, every player in parallel; a source that fails leaves the rest showing, with a note.
 */
@Component({
  selector: 'co-needs-you',
  imports: [RouterLink],
  templateUrl: './needs-you.panel.html',
})
export class NeedsYouPanel {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  protected readonly formatCents = formatCents;
  protected readonly weekDays = WEEK_DAYS;

  private readonly loadedSources = signal<Loaded[]>([]);
  private readonly failures = signal<NeedsYouFailure[]>([]);
  protected readonly loading = signal(false);
  /** Drop answers for an older list of players. */
  private readonly latest = new LatestRequest();

  protected readonly items = computed<NeedsYouItem[]>(() => {
    const arcade = this.session.arcadeMode();
    return sortItems(
      this.loadedSources().flatMap((l) => {
        switch (l.source) {
          case 'levels':
            return fromDeadlines(l.player, l.data);
          case 'inventory':
            return [...fromDocuments(l.player, l.data), ...fromDocumentsToReview(l.player, l.data)];
          case 'lives':
            return fromLives(l.player, l.data, arcade);
          case 'receipts':
            return fromReceipts(l.player, l.data);
          case 'charges':
            return fromChargesWaiting(l.player, l.data);
          case 'worlds':
            return fromOverduePayments(l.player, l.data);
          case 'renewals':
            return fromContractsEnding(l.player, l.data);
        }
      }),
    );
  });

  protected readonly notes = computed(() => failureNotes(this.failures(), (s) => this.sourceLabel(s)));

  constructor() {
    effect(() => {
      const players = this.session.entities().map((e) => ({ id: e.id, name: e.name }));
      untracked(() => void this.load(players));
    });
  }

  protected sourceLabel(source: NeedsYouSource): string {
    const item = NAV.find((n) => n.path === source);
    return item ? this.session.label(item) : source;
  }

  /** Opens the item's page with its player selected. */
  protected open(item: NeedsYouItem): void {
    this.session.selectPlayer(item.entityId);
  }

  private fetch(player: NeedsYouPlayer, source: Ask): Promise<Loaded> {
    const entityId = player.id;
    switch (source) {
      case 'levels':
        return this.api.invoke(listDeadlines, { entityId, status: 'Open' }).then((data) => ({ player, source: 'levels' as const, data }));
      case 'inventory':
        return this.api.invoke(listVaultDocuments, { entityId }).then((data) => ({ player, source: 'inventory' as const, data }));
      case 'lives':
        return this.api.invoke(getLivesAtRisk, { entityId }).then((r) => ({ player, source: 'lives' as const, data: r.lives }));
      case 'receipts':
        return this.api.invoke(listReceipts, { entityId }).then((data) => ({ player, source: 'receipts' as const, data }));
      case 'charges':
        // This month's charges, the same list the Receipts page opens on.
        return this.api.invoke(getReceiptToDo, { entityId }).then((data) => ({ player, source: 'charges' as const, data }));
      case 'worlds':
        // Every client's overdue expected payments (#41).
        return this.api.invoke(listClientProgress, { entityId }).then((data) => ({ player, source: 'worlds' as const, data }));
      case 'renewals':
        return this.api.invoke(getRenewalCalendar, { entityId }).then((data) => ({ player, source: 'renewals' as const, data }));
    }
  }

  private async load(players: NeedsYouPlayer[]): Promise<void> {
    const isCurrent = this.latest.start();
    // Old rows go while the new set loads.
    this.loadedSources.set([]);
    this.failures.set([]);
    if (!players.length) {
      this.loading.set(false);
      return;
    }
    this.loading.set(true);
    const asks = players.flatMap((player) => ASKS.map((source) => ({ player, source })));
    const answers = await Promise.allSettled(asks.map((a) => this.fetch(a.player, a.source)));
    if (!isCurrent()) return;
    const loaded: Loaded[] = [];
    const failed: NeedsYouFailure[] = [];
    answers.forEach((answer, i) => {
      if (answer.status === 'fulfilled') loaded.push(answer.value);
      else failed.push({ entityName: asks[i].player.name, source: sourceOf(asks[i].source) });
    });
    this.loadedSources.set(loaded);
    this.failures.set(failed);
    this.loading.set(false);
  }
}
