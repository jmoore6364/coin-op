import { Component, DestroyRef, effect, inject, input, output, signal } from '@angular/core';
import { Api } from '../../api/api';
import { approvePdfStatement } from '../../api/fn/ledger/approve-pdf-statement';
import { discardPdfStatement } from '../../api/fn/ledger/discard-pdf-statement';
import { listPdfStatements } from '../../api/fn/ledger/list-pdf-statements';
import { readPdfStatementAgain } from '../../api/fn/ledger/read-pdf-statement-again';
import { AccountResponse } from '../../api/models/account-response';
import { PdfStatementResponse } from '../../api/models/pdf-statement-response';
import { SessionStore } from '../../core/session.store';
import { formatDay } from '../lives/money';
import { formatUploaded } from '../receipts/receipts';
import { checkDrafts, describeFinished, draftsFrom, PDF_STATUS_LABEL, pdfStatusPill, ReviewDraft } from './pdf-review';
import { describeResult } from './statements';

/** Statements still being read change on their own: look again shortly. */
const READING_POLL_MS = 2000;

/**
 * PDF-only statements (#21) of one account: what the intake worker read, waiting for review. Nothing enters the
 * ledger until the owner approves the rows, perhaps corrected; rows already imported start left out.
 */
@Component({
  selector: 'co-pdf-statements',
  templateUrl: './pdf-statements.html',
})
export class PdfStatements {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  readonly account = input.required<AccountResponse>();
  /** Bumped by the import panel after an upload. */
  readonly refresh = input(0);
  /** After rows were imported, so the transaction list can reload. */
  readonly imported = output<void>();

  protected readonly formatDay = formatDay;
  protected readonly formatUploaded = formatUploaded;
  protected readonly statusLabel = PDF_STATUS_LABEL;
  protected readonly statusPill = pdfStatusPill;
  protected readonly describeFinished = describeFinished;

  protected readonly statements = signal<PdfStatementResponse[]>([]);
  /** The owner's edits, by statement id. */
  protected readonly drafts = signal<Record<string, ReviewDraft[]>>({});
  protected readonly error = signal<string | null>(null);
  /** The statement the error or result is about. */
  protected readonly errorFor = signal<string | null>(null);
  protected readonly result = signal<string | null>(null);
  protected readonly confirmingDiscard = signal<string | null>(null);
  protected readonly busy = signal(false);

  private poll: ReturnType<typeof setTimeout> | null = null;

  constructor() {
    effect(() => {
      this.refresh();
      void this.load(this.account().id);
    });
    inject(DestroyRef).onDestroy(() => this.stopPolling());
  }

  private async load(accountId: string): Promise<void> {
    this.stopPolling();
    try {
      const list = await this.api.invoke(listPdfStatements, { id: accountId });
      if (this.account().id !== accountId) return;
      this.statements.set(list);
      // Keep edits of statements still waiting; start fresh ones from what was read.
      const kept = this.drafts();
      const next: Record<string, ReviewDraft[]> = {};
      for (const s of list) if (s.status === 'NeedsReview') next[s.id] = kept[s.id] ?? draftsFrom(s);
      this.drafts.set(next);
      if (list.some((s) => s.status === 'Reading')) this.poll = setTimeout(() => void this.load(accountId), READING_POLL_MS);
    } catch {
      this.error.set('Could not load the PDF statements.');
      this.errorFor.set(null);
    }
  }

  private stopPolling(): void {
    if (this.poll) clearTimeout(this.poll);
    this.poll = null;
  }

  protected rowsOf(s: PdfStatementResponse): ReviewDraft[] {
    return this.drafts()[s.id] ?? [];
  }

  protected includedCount(s: PdfStatementResponse): number {
    return this.rowsOf(s).filter((d) => d.include).length;
  }

  protected edit(s: PdfStatementResponse, index: number, change: Partial<ReviewDraft>): void {
    this.drafts.update((all) => ({ ...all, [s.id]: (all[s.id] ?? []).map((d, i) => (i === index ? { ...d, ...change } : d)) }));
  }

  protected async approve(s: PdfStatementResponse): Promise<void> {
    const checked = checkDrafts(this.rowsOf(s));
    this.errorFor.set(s.id);
    this.result.set(null);
    if ('error' in checked) {
      this.error.set(checked.error);
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      const r = await this.api.invoke(approvePdfStatement, { id: s.id, body: { rows: checked.rows } });
      this.result.set(describeResult(r));
      if (r.imported > 0) this.imported.emit();
      await this.load(this.account().id);
    } catch (e: unknown) {
      this.error.set(problemText(e, 'The import failed. Nothing was imported.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async discard(s: PdfStatementResponse): Promise<void> {
    await this.run(s, () => this.api.invoke(discardPdfStatement, { id: s.id }), 'Could not discard the statement.');
    this.confirmingDiscard.set(null);
  }

  protected async readAgain(s: PdfStatementResponse): Promise<void> {
    await this.run(s, () => this.api.invoke(readPdfStatementAgain, { id: s.id }), 'Could not send the statement for reading again.');
  }

  private async run(s: PdfStatementResponse, call: () => Promise<unknown>, fallback: string): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    this.result.set(null);
    this.errorFor.set(s.id);
    try {
      await call();
      await this.load(this.account().id);
    } catch (e: unknown) {
      this.error.set(problemText(e, fallback));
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
