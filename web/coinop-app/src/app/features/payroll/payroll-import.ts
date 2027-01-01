import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule } from '@angular/forms';
import { Api } from '../../api/api';
import { getPayrollImportSettings } from '../../api/fn/payroll/get-payroll-import-settings';
import { importPayRuns } from '../../api/fn/payroll/import-pay-runs';
import { previewPayrollImport } from '../../api/fn/payroll/preview-payroll-import';
import { EntityResponse } from '../../api/models/entity-response';
import { PayrollCsvMapping } from '../../api/models/payroll-csv-mapping';
import { PayrollImportPreview } from '../../api/models/payroll-import-preview';
import { PayrollImportRequest } from '../../api/models/payroll-import-request';
import { LatestRequest } from '../../core/latest';
import { formatCents, formatDay } from '../lives/money';
import { DELIMITERS } from '../coins/statements';
import { problemText } from '../worlds/worlds';
import { cleanMapping, describeImport, FIELD_LABEL, netWarning, PREVIEW_STATUS } from './payroll';

export const MAX_PAYROLL_BYTES = 2_000_000;

/**
 * Payroll import (#43): the payroll provider's CSV export, read through a column mapping. Preview shows which of the file's
 * columns are read as what (every other column is ignored: never read, never kept) and which rows are new, then Import records
 * the new ones. The file is read in the browser and sent as text; the API keeps the pay runs and the mapping, never the file.
 */
@Component({
  selector: 'co-payroll-import',
  imports: [ReactiveFormsModule],
  templateUrl: './payroll-import.html',
})
export class PayrollImport {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);

  readonly entity = input.required<EntityResponse>();
  readonly closed = output<void>();
  /** After pay runs were imported, so the list and totals reload. */
  readonly imported = output<void>();

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly delimiters = DELIMITERS;
  protected readonly fieldLabel = FIELD_LABEL;
  protected readonly status = PREVIEW_STATUS;
  protected readonly netWarning = netWarning;

  protected readonly fileName = signal<string | null>(null);
  protected readonly content = signal<string | null>(null);
  protected readonly preview = signal<PayrollImportPreview | null>(null);
  protected readonly result = signal<string | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly canImport = computed(() => (this.preview()?.newCount ?? 0) > 0 && !this.busy());

  protected readonly mapping = this.fb.nonNullable.group({
    payDateColumn: ['Pay Date'],
    periodStartColumn: ['Period Start'],
    periodEndColumn: ['Period End'],
    employeeColumn: ['Employee'],
    grossColumn: ['Gross Pay'],
    employeeTaxesColumn: ['Employee Taxes'],
    employerTaxesColumn: ['Employer Taxes'],
    feesColumn: ['Fees'],
    otherDeductionsColumn: ['Other Deductions'],
    netColumn: ['Net Pay'],
    dateFormat: ['M/d/yyyy'],
    hasHeader: [true],
    skipRows: [0],
    delimiter: [','],
  });

  /** The mapping's column fields, in the order the form shows them. */
  protected readonly columnFields = [
    { name: 'payDateColumn', optional: false, label: 'Pay date column' },
    { name: 'periodStartColumn', optional: false, label: 'Period start column' },
    { name: 'periodEndColumn', optional: false, label: 'Period end column' },
    { name: 'employeeColumn', optional: false, label: 'Employee column' },
    { name: 'grossColumn', optional: false, label: 'Gross pay column' },
    { name: 'netColumn', optional: false, label: 'Net pay column' },
    { name: 'employeeTaxesColumn', label: 'Taxes withheld column', optional: true },
    { name: 'employerTaxesColumn', label: 'Employer taxes column', optional: true },
    { name: 'feesColumn', label: 'Fees column', optional: true },
    { name: 'otherDeductionsColumn', label: 'Other deductions column', optional: true },
  ] as const;

  private readonly settingsLoad = new LatestRequest();

  constructor() {
    effect(() => void this.loadSettings(this.entity().id));
    // A preview is only good for the mapping it was made with.
    this.mapping.valueChanges.subscribe(() => {
      this.preview.set(null);
      this.result.set(null);
    });
  }

  /** The entity's saved mapping, or the default one. Another entity's never stays. */
  private async loadSettings(entityId: string): Promise<void> {
    const isCurrent = this.settingsLoad.start();
    this.preview.set(null);
    this.result.set(null);
    try {
      const settings = await this.api.invoke(getPayrollImportSettings, { entityId });
      if (isCurrent()) this.applyMapping(settings.mapping);
    } catch {
      // Keep the form as it is.
    }
  }

  private applyMapping(m: PayrollCsvMapping): void {
    this.mapping.setValue({
      payDateColumn: m.payDateColumn,
      periodStartColumn: m.periodStartColumn,
      periodEndColumn: m.periodEndColumn,
      employeeColumn: m.employeeColumn,
      grossColumn: m.grossColumn,
      employeeTaxesColumn: m.employeeTaxesColumn ?? '',
      employerTaxesColumn: m.employerTaxesColumn ?? '',
      feesColumn: m.feesColumn ?? '',
      otherDeductionsColumn: m.otherDeductionsColumn ?? '',
      netColumn: m.netColumn,
      dateFormat: m.dateFormat,
      hasHeader: m.hasHeader,
      skipRows: m.skipRows,
      delimiter: m.delimiter ?? ',',
    });
  }

  protected async chooseFile(event: Event): Promise<void> {
    const file = (event.target as HTMLInputElement).files?.[0];
    this.preview.set(null);
    this.result.set(null);
    this.error.set(null);
    this.content.set(null);
    this.fileName.set(file?.name ?? null);
    if (!file) return;
    if (file.size > MAX_PAYROLL_BYTES) {
      this.error.set('That file is too big for a payroll export (2 MB at most).');
      return;
    }
    this.content.set(await file.text());
  }

  private request(): PayrollImportRequest | null {
    const content = this.content();
    return content ? { content, mapping: cleanMapping(this.mapping.getRawValue()) } : null;
  }

  protected async runPreview(): Promise<void> {
    const body = this.request();
    if (!body) {
      this.error.set('Choose the payroll export first.');
      return;
    }
    const entityId = this.entity().id;
    this.busy.set(true);
    this.error.set(null);
    this.result.set(null);
    try {
      const preview = await this.api.invoke(previewPayrollImport, { entityId, body });
      if (entityId === this.entity().id) this.preview.set(preview);
    } catch (e: unknown) {
      this.preview.set(null);
      this.error.set(problemText(e, 'Could not read the file. Check the column mapping.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async runImport(): Promise<void> {
    const body = this.request();
    if (!body) return;
    const entityId = this.entity().id;
    this.busy.set(true);
    this.error.set(null);
    try {
      const r = await this.api.invoke(importPayRuns, { entityId, body });
      if (entityId !== this.entity().id) return;
      this.result.set(describeImport(r));
      if (r.imported > 0) this.imported.emit();
      // Refresh so the rows now show as already recorded.
      const preview = await this.api.invoke(previewPayrollImport, { entityId, body });
      if (entityId === this.entity().id) this.preview.set(preview);
    } catch (e: unknown) {
      this.error.set(problemText(e, 'The import failed. Nothing was imported.'));
    } finally {
      this.busy.set(false);
    }
  }
}
