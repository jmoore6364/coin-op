import { Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { Api } from '../../api/api';
import { categorizeTransaction } from '../../api/fn/ledger/categorize-transaction';
import { getCategories } from '../../api/fn/ledger/get-categories';
import { getCategoryTotals } from '../../api/fn/ledger/get-category-totals';
import { listTransactionMonths } from '../../api/fn/ledger/list-transaction-months';
import { listTransactions } from '../../api/fn/ledger/list-transactions';
import { linkTransactionToSubscription } from '../../api/fn/ledger/link-transaction-to-subscription';
import { unlinkTransactionFromSubscription } from '../../api/fn/ledger/unlink-transaction-from-subscription';
import { listSubscriptions } from '../../api/fn/subscriptions/list-subscriptions';
import { markBusinessCharge } from '../../api/fn/ledger/mark-business-charge';
import { moveTransaction } from '../../api/fn/ledger/move-transaction';
import { updateCategories } from '../../api/fn/ledger/update-categories';
import { AccountResponse } from '../../api/models/account-response';
import { CategoryLine } from '../../api/models/category-line';
import { CategoryTotalsResponse } from '../../api/models/category-totals-response';
import { SubscriptionResponse } from '../../api/models/subscription-response';
import { TransactionResponse } from '../../api/models/transaction-response';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { centsToInput, formatCents, formatDay } from '../lives/money';
import { masked } from './accounts';
import { canLinkSubscription, linkableSubscriptions, linkedName, subscriptionName } from './subscription-links';
import {
  categoryLabel,
  fillLast,
  monthLabel,
  parseCategories,
  singleCategory,
  SplitDraft,
  splitLines,
  splitProblem,
  splitRemaining,
} from './transactions';

/**
 * The selected player's transactions for one month, with that month's category totals.
 * Categorize from the row, split into several categories, or move to another player on the same account.
 * Link a charge to one of the player's active subscriptions, so its last-billed date comes from the bank.
 * Only ever one player: moved transactions show under the player they were moved to.
 */
@Component({
  selector: 'co-transaction-list',
  templateUrl: './transaction-list.html',
})
export class TransactionList {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  /** The player's accounts, for the account filter. */
  readonly accounts = input.required<AccountResponse[]>();
  /** Bumped by the page after an import so the list reloads. */
  readonly refresh = input(0);
  /** A charge became a reimbursement owed by a business: the transfers change. */
  readonly changed = output<void>();

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly monthLabel = monthLabel;
  protected readonly categoryLabel = categoryLabel;
  protected readonly singleCategory = singleCategory;
  protected readonly masked = masked;
  protected readonly canLinkSubscription = canLinkSubscription;
  protected readonly subscriptionName = subscriptionName;

  protected readonly months = signal<string[]>([]);
  protected readonly month = signal<string | null>(null);
  /** The account filter, kept with the player it was picked for so it never applies to another player. */
  private readonly accountPick = signal<{ entityId: string; accountId: string } | null>(null);
  protected readonly accountId = computed(() => {
    const pick = this.accountPick();
    const current = pick && pick.entityId === this.session.activeEntity()?.id ? pick.accountId : '';
    // A closed account drops out of the list, and out of the filter with it.
    return this.accounts().some((a) => a.id === current) ? current : '';
  });
  protected readonly transactions = signal<TransactionResponse[]>([]);
  protected readonly totals = signal<CategoryTotalsResponse | null>(null);
  protected readonly categories = signal<string[]>([]);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);
  /** A different month or account is loading: its rows aren't on screen yet. */
  protected readonly monthLoading = signal(false);

  protected readonly splittingId = signal<string | null>(null);
  protected readonly splitDrafts = signal<SplitDraft[]>([]);
  protected readonly movingId = signal<string | null>(null);
  protected readonly moveTo = signal('');
  protected readonly chargingId = signal<string | null>(null);
  protected readonly chargeTo = signal('');
  protected readonly linkingId = signal<string | null>(null);
  protected readonly linkTo = signal('');
  /** The player's subscriptions, cancelled ones too so a linked charge still shows its name. */
  protected readonly subscriptions = signal<SubscriptionResponse[]>([]);
  protected readonly editingCategories = signal(false);
  protected readonly categoriesText = signal('');
  protected readonly busy = signal(false);

  protected readonly otherPlayers = computed(() => {
    const active = this.session.activeEntity();
    return this.session.entities().filter((e) => e.id !== active?.id);
  });
  /** The businesses a personal-card charge can be billed back to. */
  protected readonly businesses = computed(() => this.session.entities().filter((e) => e.kind === 'Business'));
  protected readonly linkable = computed(() => {
    const active = this.session.activeEntity();
    return active ? linkableSubscriptions(this.subscriptions(), active.id) : [];
  });
  protected readonly splitting = computed(() => this.transactions().find((t) => t.id === this.splittingId()) ?? null);
  protected readonly remaining = computed(() => {
    const t = this.splitting();
    return t ? splitRemaining(t.amountCents, this.splitDrafts()) : null;
  });
  protected readonly splitError = computed(() => {
    const t = this.splitting();
    return t ? splitProblem(t.amountCents, this.splitDrafts()) : null;
  });

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      const account = this.accountId();
      this.refresh();
      untracked(() => {
        this.splittingId.set(null);
        this.movingId.set(null);
        this.chargingId.set(null);
        this.linkingId.set(null);
        if (entity?.id !== this.loadedFor) this.editingCategories.set(false);
        this.loadedFor = entity?.id ?? null;
        if (entity) void this.loadAll(entity.id, account);
      });
    });
  }

  private loadedFor: string | null = null;
  /** Which entity, account and month the rows on screen are for. */
  private shownKey: string | null = null;
  /** The player-wide load (months, categories, subscriptions), and the month's list and totals. */
  private readonly allLoad = new LatestRequest();
  private readonly monthLoad = new LatestRequest();

  protected selectAccount(accountId: string): void {
    const entity = this.session.activeEntity();
    if (entity) this.accountPick.set({ entityId: entity.id, accountId });
  }

  /** The account filter as the API wants it. */
  private accountParam(): string | undefined {
    return this.accountId() || undefined;
  }

  private async loadAll(entityId: string, accountId: string): Promise<void> {
    const isCurrent = this.allLoad.start();
    // A month still loading for the previous pick must not land either.
    this.monthLoad.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const [months, set, subscriptions] = await Promise.all([
        this.api.invoke(listTransactionMonths, { entityId, accountId: accountId || undefined }),
        this.api.invoke(getCategories, { entityId }),
        this.api.invoke(listSubscriptions, { entityId, includeCancelled: true }),
      ]);
      // Another player or account was picked meanwhile: its own load fills the list.
      if (!isCurrent()) return;
      this.months.set(months);
      this.categories.set([...set.categories]);
      this.subscriptions.set(subscriptions);
      const current = this.month();
      if (!current || !months.includes(current)) this.month.set(months[0] ?? null);
      await this.loadMonth(entityId);
    } catch {
      if (isCurrent()) this.error.set('Could not load transactions.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  /** Loads the selected month. Drops the answer if a later month load started; throws only for the latest. */
  private async loadMonth(entityId: string): Promise<void> {
    const isCurrent = this.monthLoad.start();
    const month = this.month();
    if (!month) {
      this.monthLoading.set(false);
      this.shownKey = null;
      this.transactions.set([]);
      this.totals.set(null);
      return;
    }
    const accountId = this.accountParam();
    // A different month or account: take the old rows down now, so none of them can be acted on while the new
    // ones load. A reload of the same month (after categorizing, say) keeps its rows on screen.
    const key = `${entityId}|${accountId ?? ''}|${month}`;
    if (key !== this.shownKey) {
      this.shownKey = null;
      this.transactions.set([]);
      this.totals.set(null);
      this.monthLoading.set(true);
    }
    let list: TransactionResponse[];
    let totals: CategoryTotalsResponse;
    try {
      [list, totals] = await Promise.all([
        this.api.invoke(listTransactions, { entityId, month, accountId }),
        this.api.invoke(getCategoryTotals, { entityId, month, accountId }),
      ]);
    } catch (e: unknown) {
      if (isCurrent()) {
        this.monthLoading.set(false);
        throw e;
      }
      return;
    }
    if (!isCurrent()) return;
    this.monthLoading.set(false);
    this.shownKey = key;
    this.transactions.set(list);
    this.totals.set(totals);
  }

  private async reload(): Promise<void> {
    const entity = this.session.activeEntity();
    if (entity) await this.loadAll(entity.id, this.accountId());
  }

  protected async selectMonth(month: string): Promise<void> {
    const entity = this.session.activeEntity();
    this.month.set(month || null);
    this.splittingId.set(null);
    this.movingId.set(null);
    this.chargingId.set(null);
    this.linkingId.set(null);
    if (!entity) return;
    try {
      await this.loadMonth(entity.id);
    } catch {
      this.error.set('Could not load transactions.');
    }
  }

  /** Categories to offer on a row: the set, plus one it already has that has since been removed. */
  protected optionsFor(t: TransactionResponse): string[] {
    const current = singleCategory(t.lines);
    const set = this.categories();
    return current && !set.includes(current) ? [...set, current] : set;
  }

  protected async categorize(t: TransactionResponse, select: HTMLSelectElement): Promise<void> {
    const category = select.value;
    const lines: CategoryLine[] = category ? [{ category, amountCents: t.amountCents }] : [];
    // Refused (a closed month, say): put the picker back to what the transaction still has.
    if (!(await this.saveLines(t, lines))) select.value = singleCategory(t.lines) ?? '';
  }

  private async saveLines(t: TransactionResponse, lines: CategoryLine[]): Promise<boolean> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await this.api.invoke(categorizeTransaction, { id: t.id, body: { lines } });
      await this.reload();
      return true;
    } catch (e: unknown) {
      // Reload first: loading clears the error.
      await this.reload();
      this.error.set(problemText(e, `Could not categorize ${t.description}.`));
      return false;
    } finally {
      this.busy.set(false);
    }
  }

  protected startSplit(t: TransactionResponse): void {
    this.movingId.set(null);
    this.chargingId.set(null);
    this.linkingId.set(null);
    const abs = (c: number) => centsToInput(Math.abs(c));
    const drafts: SplitDraft[] =
      t.lines.length > 1
        ? t.lines.map((l) => ({ category: l.category, amount: abs(l.amountCents) }))
        : [
            { category: t.lines[0]?.category ?? '', amount: abs(t.amountCents) },
            { category: '', amount: '' },
          ];
    this.splitDrafts.set(drafts);
    this.splittingId.set(t.id);
  }

  protected setDraft(index: number, patch: Partial<SplitDraft>): void {
    this.splitDrafts.update((ds) => ds.map((d, i) => (i === index ? { ...d, ...patch } : d)));
  }

  protected addDraft(): void {
    this.splitDrafts.update((ds) => [...ds, { category: '', amount: '' }]);
  }

  protected removeDraft(index: number): void {
    this.splitDrafts.update((ds) => ds.filter((_, i) => i !== index));
  }

  /** Puts whatever is left to assign on the last line. */
  protected fillRemaining(): void {
    const t = this.splitting();
    if (t) this.splitDrafts.update((ds) => fillLast(t.amountCents, ds));
  }

  protected async saveSplit(): Promise<void> {
    const t = this.splitting();
    const lines = t && !this.splitError() ? splitLines(t.amountCents, this.splitDrafts()) : null;
    if (!t || !lines) return;
    if (await this.saveLines(t, lines)) this.splittingId.set(null);
  }

  protected startMove(t: TransactionResponse): void {
    this.splittingId.set(null);
    this.chargingId.set(null);
    this.linkingId.set(null);
    this.moveTo.set(this.otherPlayers()[0]?.id ?? '');
    this.movingId.set(t.id);
  }

  protected async move(t: TransactionResponse): Promise<void> {
    const target = this.moveTo();
    if (!target) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      await this.api.invoke(moveTransaction, { id: t.id, body: { entityId: target } });
      this.movingId.set(null);
      await this.reload();
    } catch (e: unknown) {
      this.error.set(problemText(e, `Could not move ${t.description}.`));
    } finally {
      this.busy.set(false);
    }
  }

  /** A charge on Personal's own account, not yet billed back to a business. */
  protected canBeBusinessCharge(t: TransactionResponse): boolean {
    return (
      this.session.activeEntity()?.kind === 'Personal' &&
      t.homeEntityId === t.entityId &&
      t.amountCents < 0 &&
      !t.reimbursementId &&
      this.businesses().length > 0
    );
  }

  protected startCharge(t: TransactionResponse): void {
    this.splittingId.set(null);
    this.movingId.set(null);
    this.linkingId.set(null);
    this.chargeTo.set(this.businesses()[0]?.id ?? '');
    this.chargingId.set(t.id);
  }

  protected async markCharge(t: TransactionResponse): Promise<void> {
    const business = this.chargeTo();
    if (!business) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      await this.api.invoke(markBusinessCharge, { id: t.id, body: { businessEntityId: business, memo: null } });
      this.chargingId.set(null);
      await this.reload();
      this.changed.emit();
    } catch (e: unknown) {
      this.error.set(problemText(e, `Could not mark ${t.description} as a business charge.`));
    } finally {
      this.busy.set(false);
    }
  }

  protected startLink(t: TransactionResponse): void {
    this.splittingId.set(null);
    this.movingId.set(null);
    this.chargingId.set(null);
    const options = this.linkable();
    const current = options.find((s) => s.id === t.subscriptionId);
    this.linkTo.set(current?.id ?? options[0]?.id ?? '');
    this.linkingId.set(t.id);
  }

  protected async link(t: TransactionResponse): Promise<void> {
    const subscriptionId = this.linkTo();
    if (!subscriptionId) return;
    await this.saveLink(t, () =>
      this.api.invoke(linkTransactionToSubscription, { id: t.id, body: { subscriptionId } }),
      `Could not link ${t.description}.`);
  }

  protected async unlink(t: TransactionResponse): Promise<void> {
    await this.saveLink(t, () => this.api.invoke(unlinkTransactionFromSubscription, { id: t.id }),
      `Could not unlink ${t.description}.`);
  }

  private async saveLink(t: TransactionResponse, call: () => Promise<TransactionResponse>, fallback: string): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      const saved = await call();
      this.transactions.update((list) => list.map((x) => (x.id === t.id ? saved : x)));
      this.linkingId.set(null);
    } catch (e: unknown) {
      this.error.set(problemText(e, fallback));
    } finally {
      this.busy.set(false);
    }
  }

  protected linkedTo(t: TransactionResponse): string | null {
    return linkedName(this.subscriptions(), t);
  }

  protected startCategories(): void {
    this.categoriesText.set(this.categories().join('\n'));
    this.editingCategories.set(true);
  }

  protected async saveCategories(): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      const saved = await this.api.invoke(updateCategories, {
        entityId: entity.id,
        body: { categories: parseCategories(this.categoriesText()) },
      });
      this.categories.set([...saved.categories]);
      this.editingCategories.set(false);
    } catch (e: unknown) {
      this.error.set(problemText(e, 'Could not save the categories.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected accountOf(t: TransactionResponse): string {
    return `${t.accountName} ${masked(t.accountLast4)}`;
  }

  protected movedFrom(t: TransactionResponse): string | null {
    if (t.homeEntityId === t.entityId) return null;
    return this.session.entities().find((e) => e.id === t.homeEntityId)?.name ?? this.session.term('anotherPlayer');
  }
}

/** The first validation message or problem title from the API, else the fallback. */
function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
