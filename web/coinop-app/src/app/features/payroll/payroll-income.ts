import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { Api } from '../../api/api';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { getIncomeVersusPayroll } from '../../api/fn/payroll/get-income-versus-payroll';
import { EntityResponse } from '../../api/models/entity-response';
import { IncomeVersusPayroll } from '../../api/models/income-versus-payroll';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatCents, formatDay } from '../lives/money';
import { ContractName, contractNames, monthLabel, toDateLabel } from './payroll';

/**
 * Where each contract coin goes (#44): one player's contract income received (deposits matched to its client contracts in
 * Worlds) against its payroll cost (gross pay, employer taxes and fees), by month and for the year to date, with the income by
 * contract. Display only: plain figures for one player, never added up across players.
 */
@Component({
  selector: 'co-payroll-income',
  templateUrl: './payroll-income.html',
})
export class PayrollIncome {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  readonly entity = input.required<EntityResponse>();
  readonly year = input.required<number>();
  /** Bumped by the page after a pay run changes, so the figures load again. */
  readonly refresh = input(0);
  /** The years with contract income or pay runs, for the page's year picker. */
  readonly years = output<number[]>();

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly monthLabel = monthLabel;
  protected readonly worlds = NAV.find((n) => n.path === 'worlds')!;

  protected readonly view = signal<IncomeVersusPayroll | null>(null);
  protected readonly names = signal<Map<string, ContractName>>(new Map());
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  protected readonly monthRows = computed(() => {
    const v = this.view();
    return v
      ? [
          ...v.months.map((m) => ({ ...m, label: monthLabel(m.month), total: false })),
          { ...v.toDate, label: toDateLabel(v.year, v.through), total: true },
        ]
      : [];
  });
  protected readonly contractRows = computed(() => {
    const v = this.view();
    const names = this.names();
    return (v?.contracts ?? []).map((c) => ({ ...c, name: names.get(c.contractId) ?? null }));
  });

  private readonly load$ = new LatestRequest();

  constructor() {
    effect(() => {
      const entityId = this.entity().id;
      const year = this.year();
      this.refresh();
      void this.load(entityId, year);
    });
  }

  private async load(entityId: string, year: number): Promise<void> {
    const isCurrent = this.load$.start();
    // Clear the old figures while the new ones load.
    this.view.set(null);
    this.loading.set(true);
    this.error.set(null);
    try {
      const [view, progress] = await Promise.all([
        this.api.invoke(getIncomeVersusPayroll, { entityId, year }),
        // The names are Worlds'; without them the figures still show.
        this.api.invoke(listClientProgress, { entityId }).catch(() => []),
      ]);
      if (!isCurrent()) return;
      this.names.set(contractNames(progress));
      this.view.set(view);
      this.years.emit(view.years);
    } catch {
      if (isCurrent()) this.error.set('Could not load contract income and payroll.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }
}
