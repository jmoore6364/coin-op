import { Component, effect, inject, input, output, signal, untracked } from '@angular/core';
import { Api } from '../../api/api';
import { closePeriod } from '../../api/fn/ledger/close-period';
import { enterStatementBalance } from '../../api/fn/ledger/enter-statement-balance';
import { listAccountPeriods } from '../../api/fn/ledger/list-account-periods';
import { reconcilePeriod } from '../../api/fn/ledger/reconcile-period';
import { reopenPeriod } from '../../api/fn/ledger/reopen-period';
import { AccountPeriodResponse } from '../../api/models/account-period-response';
import { AccountResponse } from '../../api/models/account-response';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { formatCents } from '../lives/money';
import { masked } from './accounts';
import { balanceToInput, canReconcile, needsOpening, parseBalance, STATUS_LABEL, STATUS_PILL } from './periods';
import { monthLabel } from './transactions';

/**
 * One account's months: the cash balance at the end of each, and where it stands against the statement.
 * Enter the statement's ending balance, reconcile when the difference is zero, then close the month.
 * A closed month refuses imports, categorizing and moves until it is reopened with a reason.
 */
@Component({
  selector: 'co-account-periods',
  templateUrl: './account-periods.html',
})
export class AccountPeriods {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  readonly account = input.required<AccountResponse>();
  /** Bumped by the page after an import: the months change. */
  readonly refresh = input(0);
  readonly closed = output<void>();

  protected readonly formatCents = formatCents;
  protected readonly monthLabel = monthLabel;
  protected readonly masked = masked;
  protected readonly statusPill = STATUS_PILL;
  protected readonly canReconcile = canReconcile;

  protected readonly periods = signal<AccountPeriodResponse[]>([]);
  protected readonly loading = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  /** The month whose statement balance is being entered. */
  protected readonly enteringFor = signal<string | null>(null);
  protected readonly openingText = signal('');
  protected readonly endingText = signal('');
  protected readonly askOpening = signal(false);
  protected readonly formError = signal<string | null>(null);

  protected readonly confirmingClose = signal<string | null>(null);
  protected readonly reopeningFor = signal<string | null>(null);
  protected readonly reason = signal('');

  constructor() {
    effect(() => {
      const id = this.account().id;
      this.refresh();
      untracked(() => {
        this.enteringFor.set(null);
        this.confirmingClose.set(null);
        this.reopeningFor.set(null);
        void this.load(id);
      });
    });
  }

  protected status(p: AccountPeriodResponse): string {
    const label = STATUS_LABEL[p.status];
    return this.session.arcadeMode() ? label.arcade : label.plain;
  }

  /** Drops months for an account that is no longer open here, or an older reload. */
  private readonly periodsLoad = new LatestRequest();

  private async load(accountId: string): Promise<void> {
    const isCurrent = this.periodsLoad.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const periods = await this.api.invoke(listAccountPeriods, { id: accountId });
      if (isCurrent()) this.periods.set(periods);
    } catch {
      if (isCurrent()) this.error.set('Could not load the months.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private replace(saved: AccountPeriodResponse): void {
    this.periods.update((ps) => ps.map((p) => (p.period === saved.period ? saved : p)));
  }

  protected startBalance(p: AccountPeriodResponse): void {
    this.confirmingClose.set(null);
    this.reopeningFor.set(null);
    this.askOpening.set(needsOpening(p) || p.openingEntered);
    this.openingText.set(p.openingEntered ? balanceToInput(p.openingCents) : '');
    this.endingText.set(balanceToInput(p.statementEndingCents));
    this.formError.set(null);
    this.enteringFor.set(p.period);
  }

  protected async saveBalance(p: AccountPeriodResponse): Promise<void> {
    const ending = parseBalance(this.endingText());
    const openingText = this.openingText().trim();
    const opening = this.askOpening() && openingText ? parseBalance(openingText) : null;
    if (ending === null || (this.askOpening() && openingText && opening === null)) {
      this.formError.set('Enter amounts in dollars, like 1,234.56 or -25.00.');
      return;
    }
    if (needsOpening(p) && opening === null) {
      this.formError.set('Enter the opening balance: there is no earlier month to carry it from.');
      return;
    }
    this.busy.set(true);
    this.formError.set(null);
    try {
      this.replace(
        await this.api.invoke(enterStatementBalance, { id: this.account().id, month: p.period, body: { openingCents: opening, endingCents: ending } }),
      );
      this.enteringFor.set(null);
      // Later months open where this one closes.
      await this.load(this.account().id);
    } catch (e: unknown) {
      this.formError.set(problemText(e, 'The API rejected the balance.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async reconcile(p: AccountPeriodResponse): Promise<void> {
    await this.act(() => this.api.invoke(reconcilePeriod, { id: this.account().id, month: p.period }), 'Could not reconcile the month.');
  }

  protected async close(p: AccountPeriodResponse): Promise<void> {
    this.confirmingClose.set(null);
    await this.act(() => this.api.invoke(closePeriod, { id: this.account().id, month: p.period }), 'Could not close the month.');
  }

  protected startReopen(p: AccountPeriodResponse): void {
    this.enteringFor.set(null);
    this.reason.set('');
    this.reopeningFor.set(p.period);
  }

  protected async reopen(p: AccountPeriodResponse): Promise<void> {
    const reason = this.reason().trim();
    if (!reason) {
      this.error.set('Say why the month is being reopened.');
      return;
    }
    const ok = await this.act(() => this.api.invoke(reopenPeriod, { id: this.account().id, month: p.period, body: { reason } }), 'Could not reopen the month.');
    if (ok) this.reopeningFor.set(null);
  }

  private async act(call: () => Promise<AccountPeriodResponse>, fallback: string): Promise<boolean> {
    this.busy.set(true);
    this.error.set(null);
    try {
      this.replace(await call());
      return true;
    } catch (e: unknown) {
      this.error.set(problemText(e, fallback));
      await this.load(this.account().id);
      return false;
    } finally {
      this.busy.set(false);
    }
  }
}

/** The first validation message or problem title from the API, else the fallback. */
function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
