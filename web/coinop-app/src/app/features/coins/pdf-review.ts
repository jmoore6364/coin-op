/** PDF-only statements (#21): helpers for the review screen. The API checks every file and row; these only save a wasted request. */

import type { PdfStatementResponse } from '../../api/models/pdf-statement-response';
import type { PdfStatementStatus } from '../../api/models/pdf-statement-status';
import type { ReviewedRow } from '../../api/models/reviewed-row';
import { centsToInput, parseDollars } from '../lives/money';

/** Same limit as the API. */
export const MAX_PDF_BYTES = 10 * 1024 * 1024;

/** A PDF by its name or type; the API still checks the content. */
export function isPdfFile(file: { name: string; type: string }): boolean {
  return file.type === 'application/pdf' || file.name.toLowerCase().endsWith('.pdf');
}

export const PDF_STATUS_LABEL: Record<PdfStatementStatus, string> = {
  Reading: 'reading…',
  NeedsReview: 'needs review',
  Unreadable: 'unreadable',
  NotSetUp: 'not set up',
  Imported: 'imported',
  Discarded: 'discarded',
};

/** The pill class for a status: work waiting for the owner stands out. */
export function pdfStatusPill(status: PdfStatementStatus): string {
  if (status === 'NeedsReview') return 'pill-warn';
  if (status === 'Unreadable' || status === 'NotSetUp') return 'pill-crit';
  if (status === 'Imported') return 'pill-good';
  return 'pill-idle';
}

/** Parses a signed amount ("-42.15", "(42.15)", "$1,800.00") into cents. Null if it isn't one. */
export function parseSignedDollars(text: string): number | null {
  let t = text.trim();
  let negative = false;
  if (t.startsWith('(') && t.endsWith(')')) {
    negative = true;
    t = t.slice(1, -1).trim();
  } else if (t.startsWith('-')) {
    negative = true;
    t = t.slice(1).trim();
  } else if (t.startsWith('+')) {
    t = t.slice(1).trim();
  }
  const cents = parseDollars(t);
  if (cents === null) return null;
  return negative ? -cents : cents;
}

/** Signed cents as an editable amount: -4215 -> "-42.15". */
export function centsToSignedInput(cents: number): string {
  return cents < 0 ? `-${centsToInput(-cents)}` : centsToInput(cents);
}

/** One row as the owner is reviewing it. */
export interface ReviewDraft {
  include: boolean;
  date: string;
  description: string;
  amount: string;
  alreadyImported: boolean;
}

/** The read rows as drafts; rows already in the ledger start left out. */
export function draftsFrom(s: PdfStatementResponse): ReviewDraft[] {
  return s.rows.map((r) => ({
    include: !r.alreadyImported,
    date: r.postedOn,
    description: r.description,
    amount: centsToSignedInput(r.amountCents),
    alreadyImported: r.alreadyImported,
  }));
}

/** The rows to approve, or the first problem in words. */
export function checkDrafts(drafts: ReviewDraft[]): { rows: ReviewedRow[] } | { error: string } {
  const rows: ReviewedRow[] = [];
  for (const [i, d] of drafts.entries()) {
    if (!d.include) continue;
    const n = i + 1;
    if (!/^\d{4}-\d{2}-\d{2}$/.test(d.date)) return { error: `Row ${n}: enter the date.` };
    if (!d.description.trim()) return { error: `Row ${n}: enter the description.` };
    const cents = parseSignedDollars(d.amount);
    if (cents === null || cents === 0) return { error: `Row ${n}: enter the amount, like -42.15 for money out.` };
    rows.push({ postedOn: d.date, description: d.description.trim(), amountCents: cents });
  }
  if (rows.length === 0) return { error: 'Pick at least one row to import.' };
  return { rows };
}

export function describeFinished(s: PdfStatementResponse): string {
  const imported = s.importedCount ?? 0;
  const skipped = s.skippedCount ?? 0;
  return `Imported ${imported} row${imported === 1 ? '' : 's'}` + (skipped > 0 ? `, skipped ${skipped} already imported.` : '.');
}
