import { Component, effect, inject, input, output, signal } from '@angular/core';
import { Api } from '../../api/api';
import { listPaymentSuggestions } from '../../api/fn/clients/list-payment-suggestions';
import { matchExpectedPayment } from '../../api/fn/clients/match-expected-payment';
import { rejectPaymentSuggestion } from '../../api/fn/clients/reject-payment-suggestion';
import { DepositSuggestions } from '../../api/models/deposit-suggestions';
import { PaymentSuggestion } from '../../api/models/payment-suggestion';
import { LatestRequest } from '../../core/latest';
import { formatCents, formatDay } from '../lives/money';
import { paymentAmountLabel, problemText, receivedLabel } from './worlds';

/** One suggestion as a row: the deposit with one expected payment it may be. */
interface SuggestionRow {
  key: string;
  deposit: DepositSuggestions['deposit'];
  suggestion: PaymentSuggestion;
  first: boolean;
}

type Ask = 'confirm' | 'partial' | 'reject';

const ASK_TEXT: Record<Ask, string> = { confirm: 'Pays it in full?', partial: 'Pays part of it?', reject: 'Not this one?' };
const ASK_YES: Record<Ask, string> = { confirm: 'Yes, confirm', partial: 'Yes, part paid', reject: 'Yes, reject' };

/**
 * Worlds (#40): match payments. The player's deposits not matched yet, each with the expected payments it may be (best
 * first), the score and why. Confirm (in full or in part) or reject each one, after asking; nothing is ever matched without
 * a yes. Deposits come in from imported statements a moment after the import, so the list can be reloaded.
 */
@Component({
  selector: 'co-match-payments',
  templateUrl: './match-payments.html',
})
export class MatchPayments {
  private readonly api = inject(Api);

  readonly entityId = input.required<string>();
  /**
   * Bumped by the page after a deposit is matched or unmatched by hand from the payments table, so a suggestion for a
   * deposit that was just matched (or one that can be matched again) follows.
   */
  readonly version = input(0);
  /** A deposit was matched: the page reloads what it shows. */
  readonly matched = output<void>();

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly paymentAmountLabel = paymentAmountLabel;
  protected readonly receivedLabel = receivedLabel;
  protected readonly askText = ASK_TEXT;
  protected readonly askYes = ASK_YES;

  protected readonly rows = signal<SuggestionRow[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly saving = signal(false);
  /** The row being asked about, and what for. */
  protected readonly asking = signal<{ key: string; kind: Ask } | null>(null);

  private readonly load = new LatestRequest();
  private lastEntity = '';

  constructor() {
    effect(() => {
      const entityId = this.entityId();
      this.version();
      // Another player's suggestions never stay up. Reloaded for the same player, the rows stay until the new list comes.
      if (entityId !== this.lastEntity) {
        this.lastEntity = entityId;
        this.rows.set([]);
        this.notice.set(null);
      }
      // What was being asked about may be gone (matched by hand).
      this.asking.set(null);
      void this.reload(entityId);
    });
  }

  protected refresh(): void {
    void this.reload(this.entityId());
  }

  private async reload(entityId: string): Promise<void> {
    const isCurrent = this.load.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listPaymentSuggestions, { entityId });
      if (!isCurrent()) return;
      this.rows.set(
        list.flatMap((d) =>
          d.suggestions.map((s, i) => ({ key: `${d.deposit.transactionId}:${s.payment.id}`, deposit: d.deposit, suggestion: s, first: i === 0 })),
        ),
      );
    } catch {
      if (isCurrent()) this.error.set('Could not load the suggested matches.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  protected ask(row: SuggestionRow, kind: Ask): void {
    this.error.set(null);
    this.asking.set({ key: row.key, kind });
  }

  protected async answer(row: SuggestionRow): Promise<void> {
    const a = this.asking();
    if (!a || a.key !== row.key) return;
    const entityId = this.entityId();
    const { deposit, suggestion } = row;
    const what = `${deposit.description || 'the deposit'} (${formatCents(deposit.amountCents)})`;
    this.saving.set(true);
    this.error.set(null);
    try {
      if (a.kind === 'reject') {
        await this.api.invoke(rejectPaymentSuggestion, {
          entityId,
          body: { transactionId: deposit.transactionId, expectedPaymentId: suggestion.payment.id },
        });
      } else {
        await this.api.invoke(matchExpectedPayment, {
          id: suggestion.payment.id,
          entityId,
          body: { transactionId: deposit.transactionId, partial: a.kind === 'partial' },
        });
      }
      // The answer belongs to the player it was given for.
      if (this.entityId() !== entityId) return;
      this.asking.set(null);
      this.notice.set(
        a.kind === 'reject'
          ? `${what} is not ${suggestion.payment.label}.`
          : `Matched ${what} to ${suggestion.payment.label}${a.kind === 'partial' ? ' as part of it' : ''}.`,
      );
      if (a.kind !== 'reject') this.matched.emit();
      await this.reload(entityId);
    } catch (e) {
      if (this.entityId() !== entityId) return;
      this.error.set(problemText(e, 'Could not save that. Reload and try again.'));
    } finally {
      this.saving.set(false);
    }
  }
}
