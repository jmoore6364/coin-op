import { Component, computed, effect, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule } from '@angular/forms';
import { Api } from '../../api/api';
import { createPayRun } from '../../api/fn/payroll/create-pay-run';
import { deletePayRun } from '../../api/fn/payroll/delete-pay-run';
import { getPayrollTotals } from '../../api/fn/payroll/get-payroll-totals';
import { listPayRuns } from '../../api/fn/payroll/list-pay-runs';
import { updatePayRun } from '../../api/fn/payroll/update-pay-run';
import { PayRunResponse } from '../../api/models/pay-run-response';
import { PayrollTotals } from '../../api/models/payroll-totals';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatCents, formatDay, today } from '../lives/money';
import { problemText } from '../worlds/worlds';
import { PayrollImport } from './payroll-import';
import { PayrollIncome } from './payroll-income';
import { buildDetails, formNetWarning, monthLabel, netWarning, PayRunForm, toForm, yearOptions } from './payroll';

/**
 * Payroll (#43): the selected player's pay runs for a year, entered by hand or imported from the payroll provider's CSV
 * export, with totals by month and for the year. Coin-Op only records pay runs; it never runs payroll or moves money. Totals
 * are for one player only, never across players.
 */
@Component({
  selector: 'co-payroll-page',
  imports: [ReactiveFormsModule, PayrollImport, PayrollIncome],
  templateUrl: './payroll.page.html',
})
export class PayrollPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'payroll')!;
  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly monthLabel = monthLabel;
  protected readonly netWarning = netWarning;

  private readonly thisYear = Number(today().slice(0, 4));
  protected readonly year = signal(this.thisYear);
  protected readonly runs = signal<PayRunResponse[]>([]);
  protected readonly totals = signal<PayrollTotals | null>(null);
  /** True until the first list arrives, so totals are never read from an empty list. */
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  /** The months with pay runs, then the year's total. */
  protected readonly totalRows = computed(() => {
    const t = this.totals();
    return t ? [...t.months, t.yearTotal] : [];
  });
  /** The years with contract income or pay runs, from the income view (#44). */
  protected readonly incomeYears = signal<number[]>([]);
  protected readonly years = computed(() =>
    yearOptions([...(this.totals()?.years ?? []), ...this.incomeYears()], this.thisYear, this.year()),
  );
  /** Bumped after a pay run changes, so the income view loads again. */
  protected readonly refresh = signal(0);

  /** null = form closed, 'new' = adding, otherwise the id being edited. */
  protected readonly editing = signal<string | 'new' | null>(null);
  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly importing = signal(false);
  protected readonly saving = signal(false);
  protected readonly formError = signal<string | null>(null);

  protected readonly form = this.fb.nonNullable.group({
    payDate: [today()],
    periodStart: [''],
    periodEnd: [''],
    employeeLabel: [''],
    gross: [''],
    employeeTaxes: [''],
    employerTaxes: [''],
    fees: [''],
    otherDeductions: [''],
    net: [''],
  });

  private readonly load$ = new LatestRequest();
  private lastEntity = '';

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      const year = this.year();
      if (entity) void this.load(entity.id, year);
    });
  }

  private async load(entityId: string, year: number): Promise<void> {
    const isCurrent = this.load$.start();
    if (entityId !== this.lastEntity) {
      // Another player's pay runs and open forms never stay up.
      this.lastEntity = entityId;
      this.editing.set(null);
      this.importing.set(false);
      this.confirmingDelete.set(null);
      this.notice.set(null);
      this.incomeYears.set([]);
    }
    // Clear the old rows while the new set loads.
    this.runs.set([]);
    this.totals.set(null);
    this.loading.set(true);
    this.error.set(null);
    try {
      const [runs, totals] = await Promise.all([
        this.api.invoke(listPayRuns, { entityId, year }),
        this.api.invoke(getPayrollTotals, { entityId, year }),
      ]);
      if (!isCurrent()) return;
      this.runs.set(runs);
      this.totals.set(totals);
    } catch {
      if (isCurrent()) this.error.set('Could not load pay runs.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private reload(): Promise<void> {
    this.refresh.update((n) => n + 1);
    const entity = this.session.activeEntity();
    return entity ? this.load(entity.id, this.year()) : Promise.resolve();
  }

  protected pickYear(value: string): void {
    const y = Number(value);
    if (Number.isInteger(y) && y > 0) this.year.set(y);
  }

  protected startAdd(): void {
    this.importing.set(false);
    this.form.reset({
      payDate: today(),
      periodStart: '',
      periodEnd: '',
      employeeLabel: this.runs()[0]?.employeeLabel ?? '',
      gross: '',
      employeeTaxes: '',
      employerTaxes: '',
      fees: '',
      otherDeductions: '',
      net: '',
    });
    this.formError.set(null);
    this.editing.set('new');
  }

  protected startEdit(r: PayRunResponse): void {
    this.importing.set(false);
    this.form.reset(toForm(r));
    this.formError.set(null);
    this.editing.set(r.id);
  }

  protected startImport(): void {
    this.editing.set(null);
    this.importing.set(true);
  }

  protected closeForm(): void {
    this.editing.set(null);
  }

  /** The net pay warning while the form is filled in; it saves either way. */
  protected formWarning(): string | null {
    return formNetWarning(this.form.getRawValue() as PayRunForm);
  }

  protected async save(): Promise<void> {
    const editing = this.editing();
    const entity = this.session.activeEntity();
    if (!editing || !entity) return;
    const built = buildDetails(this.form.getRawValue());
    if ('error' in built) {
      this.formError.set(built.error);
      return;
    }

    this.saving.set(true);
    this.formError.set(null);
    try {
      const saved =
        editing === 'new'
          ? await this.api.invoke(createPayRun, { entityId: entity.id, body: built.details })
          : await this.api.invoke(updatePayRun, { id: editing, entityId: entity.id, body: built.details });
      // The player changed while it saved: its answer does not belong on this page.
      if (this.session.activeEntity()?.id !== entity.id) return;
      this.editing.set(null);
      this.notice.set(saved.netMismatch ? `Saved. ${netWarning(saved.netCents, saved.expectedNetCents)}` : null);
      // Show the year the pay run is in.
      const year = Number(saved.payDate.slice(0, 4));
      if (year !== this.year()) this.year.set(year);
      else await this.reload();
    } catch (e: unknown) {
      this.formError.set(problemText(e, 'The API rejected the pay run. Check the fields and try again.'));
    } finally {
      this.saving.set(false);
    }
  }

  protected async remove(r: PayRunResponse): Promise<void> {
    this.confirmingDelete.set(null);
    try {
      await this.api.invoke(deletePayRun, { id: r.id, entityId: r.entityId });
      if (this.editing() === r.id) this.editing.set(null);
      await this.reload();
    } catch {
      this.error.set(`Could not delete the pay run of ${formatDay(r.payDate)}.`);
    }
  }

  protected async afterImport(): Promise<void> {
    await this.reload();
  }
}
