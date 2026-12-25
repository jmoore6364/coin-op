import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule } from '@angular/forms';
import { Api } from '../../api/api';
import { getImportSettings } from '../../api/fn/ledger/get-import-settings';
import { importStatement } from '../../api/fn/ledger/import-statement';
import { listCsvPresets } from '../../api/fn/ledger/list-csv-presets';
import { previewStatement } from '../../api/fn/ledger/preview-statement';
import { AccountResponse } from '../../api/models/account-response';
import { CsvAmountStyle } from '../../api/models/csv-amount-style';
import { CsvMapping } from '../../api/models/csv-mapping';
import { CsvPreset } from '../../api/models/csv-preset';
import { StatementFileRequest } from '../../api/models/statement-file-request';
import { StatementFormat } from '../../api/models/statement-format';
import { StatementPreview } from '../../api/models/statement-preview';
import { SessionStore } from '../../core/session.store';
import { formatCents, formatDay } from '../lives/money';
import { cleanMapping, DELIMITERS, describeResult, detectFormat, MAX_STATEMENT_BYTES } from './statements';

/**
 * Statement import for one account: pick a CSV or OFX/QFX file, check the preview, then import.
 * The file is read in the browser and sent as text; the API keeps the rows, never the file.
 */
@Component({
  selector: 'co-statement-import',
  imports: [ReactiveFormsModule],
  templateUrl: './statement-import.html',
})
export class StatementImport {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  readonly account = input.required<AccountResponse>();
  readonly closed = output<void>();
  /** After rows were imported, so the transaction list can reload. */
  readonly imported = output<void>();

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly delimiters = DELIMITERS;

  protected readonly presets = signal<CsvPreset[]>([]);
  protected readonly fileName = signal<string | null>(null);
  protected readonly content = signal<string | null>(null);
  protected readonly format = signal<StatementFormat | null>(null);
  protected readonly preview = signal<StatementPreview | null>(null);
  protected readonly result = signal<string | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  protected readonly canImport = computed(() => (this.preview()?.newCount ?? 0) > 0 && !this.busy());

  protected readonly mapping = this.fb.nonNullable.group({
    preset: [''],
    dateColumn: ['Date'],
    dateFormat: ['M/d/yyyy'],
    descriptionColumn: ['Description'],
    amountStyle: ['SignedAmount' as CsvAmountStyle],
    amountColumn: ['Amount'],
    debitColumn: ['Debit'],
    creditColumn: ['Credit'],
    chargesArePositive: [false],
    skipRows: [0],
    hasHeader: [true],
    delimiter: [','],
  });

  constructor() {
    void this.loadPresets();
    effect(() => void this.loadSettings(this.account().id));
    // A preview is only good for the mapping it was made with.
    this.mapping.valueChanges.subscribe(() => {
      this.preview.set(null);
      this.result.set(null);
    });
  }

  private async loadPresets(): Promise<void> {
    try {
      this.presets.set(await this.api.invoke(listCsvPresets));
    } catch {
      this.presets.set([]);
    }
  }

  private async loadSettings(accountId: string): Promise<void> {
    try {
      const saved = (await this.api.invoke(getImportSettings, { id: accountId })).csv;
      if (saved) this.applyMapping(saved, '');
    } catch {
      // Keep the defaults.
    }
  }

  private applyMapping(m: CsvMapping, preset: string): void {
    this.mapping.setValue({
      preset,
      dateColumn: m.dateColumn,
      dateFormat: m.dateFormat,
      descriptionColumn: m.descriptionColumn,
      amountStyle: m.amountStyle,
      amountColumn: m.amountColumn ?? '',
      debitColumn: m.debitColumn ?? '',
      creditColumn: m.creditColumn ?? '',
      chargesArePositive: m.chargesArePositive,
      skipRows: m.skipRows,
      hasHeader: m.hasHeader,
      delimiter: m.delimiter ?? ',',
    });
  }

  protected choosePreset(id: string): void {
    const preset = this.presets().find((p) => p.id === id);
    if (preset) this.applyMapping(preset.mapping, id);
  }

  protected async chooseFile(event: Event): Promise<void> {
    const file = (event.target as HTMLInputElement).files?.[0];
    this.preview.set(null);
    this.result.set(null);
    this.error.set(null);
    this.content.set(null);
    this.fileName.set(file?.name ?? null);
    if (!file) return;
    if (file.size > MAX_STATEMENT_BYTES) {
      this.error.set('That file is too big for a statement (2 MB at most).');
      return;
    }
    const text = await file.text();
    this.content.set(text);
    this.format.set(detectFormat(file.name, text));
  }

  private request(): StatementFileRequest | null {
    const content = this.content();
    const format = this.format();
    if (!content || !format) return null;
    const { preset: _, ...m } = this.mapping.getRawValue();
    return {
      fileName: this.fileName(),
      content,
      format,
      csv: format === 'Csv' ? cleanMapping(m) : null,
    };
  }

  protected async runPreview(): Promise<void> {
    const body = this.request();
    if (!body) {
      this.error.set('Choose a statement file first.');
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    this.result.set(null);
    try {
      this.preview.set(await this.api.invoke(previewStatement, { id: this.account().id, body }));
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
    this.busy.set(true);
    this.error.set(null);
    try {
      const r = await this.api.invoke(importStatement, { id: this.account().id, body });
      this.result.set(describeResult(r));
      if (r.imported > 0) this.imported.emit();
      // Refresh so the rows now show as already imported.
      this.preview.set(await this.api.invoke(previewStatement, { id: this.account().id, body }));
    } catch (e: unknown) {
      this.error.set(problemText(e, 'The import failed. Nothing was imported.'));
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
