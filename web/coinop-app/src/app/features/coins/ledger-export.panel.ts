import { Component, effect, inject, signal } from '@angular/core';
import { Api } from '../../api/api';
import { exportLedger } from '../../api/fn/ledger/export-ledger';
import { SessionStore } from '../../core/session.store';
import { today } from '../lives/money';
import { ExportMode, exportParams, fileNameFrom, previousMonth } from './ledger-export';

/**
 * The ledger export for the accountant: the selected player's transactions and transfers for a month or a date
 * range, as a CSV file. Only the selected player: money never mixes between entities.
 */
@Component({
  selector: 'co-ledger-export',
  templateUrl: './ledger-export.panel.html',
})
export class LedgerExportPanel {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  protected readonly mode = signal<ExportMode>('month');
  protected readonly month = signal(previousMonth(today()));
  protected readonly from = signal('');
  protected readonly to = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly done = signal<string | null>(null);

  constructor() {
    // A message left over belongs to the previous player.
    effect(() => {
      this.session.activeEntity();
      this.error.set(null);
      this.done.set(null);
    });
  }

  protected async download(): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity) return;
    const params = exportParams(entity.id, this.mode(), this.month(), this.from(), this.to());
    this.done.set(null);
    if ('error' in params) {
      this.error.set(params.error);
      return;
    }

    this.busy.set(true);
    this.error.set(null);
    try {
      const response = await this.api.invoke$Response(exportLedger, params);
      const name = fileNameFrom(response.headers.get('Content-Disposition'), 'ledger-export.csv');
      // The byte order mark is dropped when the text is read; put it back so spreadsheets read it as UTF-8.
      const blob = new Blob(['\uFEFF', response.body], { type: 'text/csv;charset=utf-8' });
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = name;
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      this.done.set(`Downloaded ${name}.`);
    } catch (e: unknown) {
      this.error.set((e as { status?: number }).status === 400 ? 'Check the month or days and try again.' : 'Could not export the ledger.');
    } finally {
      this.busy.set(false);
    }
  }
}
