import { Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { Api } from '../../api/api';
import { clearNoReceiptNeeded } from '../../api/fn/ledger/clear-no-receipt-needed';
import { getReceiptToDo } from '../../api/fn/ledger/get-receipt-to-do';
import { listTransactionMonths } from '../../api/fn/ledger/list-transaction-months';
import { markNoReceiptNeeded } from '../../api/fn/ledger/mark-no-receipt-needed';
import { matchReceipt } from '../../api/fn/ledger/match-receipt';
import { ReceiptToDoResponse } from '../../api/models/receipt-to-do-response';
import { ReceiptToMatch } from '../../api/models/receipt-to-match';
import { TransactionResponse } from '../../api/models/transaction-response';
import { SessionStore } from '../../core/session.store';
import { monthLabel } from '../coins/transactions';
import { monthOptions, thisMonth } from '../home/home';
import { formatCents, formatDay } from '../lives/money';
import { daysLabel, splitCharges, windowLabel } from './matching';
import { formatTotal } from './receipts';

/** A receipt matched to a charge (or unmatched, when the transaction is null). */
export interface MatchChange {
  receiptId: string;
  transaction: TransactionResponse | null;
}

/**
 * Receipts matching (#20): the selected player's to-do list. Confirmed receipts without a charge, each with the
 * same-amount charges posted near its date (closest first) to match it to; and the month's charges without a
 * receipt, which can be marked as needing none. Never across players.
 */
@Component({
  selector: 'co-receipt-matches',
  templateUrl: './receipt-matches.html',
})
export class ReceiptMatches {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  /** Bumped by the page when receipts change (one confirmed, one unmatched): the list is loaded again. */
  readonly refresh = input(0);
  readonly matched = output<MatchChange>();

  protected readonly formatDay = formatDay;
  protected readonly formatCents = formatCents;
  protected readonly formatTotal = formatTotal;
  protected readonly daysLabel = daysLabel;
  protected readonly windowLabel = windowLabel;
  protected readonly monthLabel = monthLabel;

  protected readonly month = signal(thisMonth());
  protected readonly months = signal<string[]>([thisMonth()]);
  protected readonly todo = signal<ReceiptToDoResponse | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly actionError = signal<string | null>(null);
  protected readonly busy = signal(false);

  protected readonly charges = computed(() => splitCharges(this.todo()?.charges ?? []));

  private loadToken = 0;
  private entityId: string | null = null;

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.refresh();
      if (!entity) return;
      untracked(() => {
        // Another player: start again from this month.
        if (entity.id !== this.entityId) {
          this.entityId = entity.id;
          this.month.set(thisMonth());
          this.months.set([thisMonth()]);
          this.todo.set(null);
          this.actionError.set(null);
        }
        void this.load(entity.id);
      });
    });
  }

  private async load(entityId: string): Promise<void> {
    const token = ++this.loadToken;
    this.error.set(null);
    try {
      const [months, todo] = await Promise.all([
        this.api.invoke(listTransactionMonths, { entityId }),
        this.api.invoke(getReceiptToDo, { entityId, month: this.month() }),
      ]);
      if (token !== this.loadToken) return;
      this.months.set(monthOptions(thisMonth(), months));
      this.todo.set(todo);
    } catch {
      if (token === this.loadToken) this.error.set('Could not load the receipts to match.');
    }
  }

  protected selectMonth(month: string): void {
    const entity = this.session.activeEntity();
    if (!entity || !month) return;
    this.month.set(month);
    void this.load(entity.id);
  }

  /** Confirms a suggestion: the ledger records the match, and both leave the to-do list. */
  protected async match(r: ReceiptToMatch, t: TransactionResponse): Promise<void> {
    await this.act(async () => {
      const saved = await this.api.invoke(matchReceipt, { id: t.id, body: { receiptId: r.receiptId } });
      this.matched.emit({ receiptId: r.receiptId, transaction: saved });
    }, 'Could not match it. Try again.');
  }

  protected async noReceiptNeeded(t: TransactionResponse, notNeeded: boolean): Promise<void> {
    await this.act(async () => {
      if (notNeeded) await this.api.invoke(markNoReceiptNeeded, { id: t.id });
      else await this.api.invoke(clearNoReceiptNeeded, { id: t.id });
    }, 'Could not save. Try again.');
  }

  private async act(action: () => Promise<void>, fallback: string): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity || this.busy()) return;
    this.busy.set(true);
    this.actionError.set(null);
    try {
      await action();
      await this.load(entity.id);
    } catch (e) {
      this.actionError.set(problemText(e, fallback));
    } finally {
      this.busy.set(false);
    }
  }
}

function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
