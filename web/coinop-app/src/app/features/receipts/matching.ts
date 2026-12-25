/** Receipts matching (#20): helpers for the to-do list. The API makes the suggestions; these only word them. */

import type { ReceiptResponse } from '../../api/models/receipt-response';
import type { TransactionResponse } from '../../api/models/transaction-response';
import { formatDay } from '../lives/money';

/** How far a suggested charge posted from the receipt date, in words. */
export function daysLabel(daysAfter: number): string {
  if (daysAfter === 0) return 'same day';
  const n = Math.abs(daysAfter);
  const unit = n === 1 ? 'day' : 'days';
  return daysAfter > 0 ? `${n} ${unit} later` : `${n} ${unit} before`;
}

/** The suggestion window, like "posted 0 to 5 days after the receipt date". */
export function windowLabel(daysBefore: number, daysAfter: number): string {
  return daysBefore > 0
    ? `posted from ${daysBefore} ${daysBefore === 1 ? 'day' : 'days'} before to ${daysAfter} days after the receipt date`
    : `posted on the receipt date or up to ${daysAfter} days after`;
}

/** The month's charges without a receipt, split into the ones still to do and the ones marked as needing none. */
export function splitCharges(charges: readonly TransactionResponse[]): { open: TransactionResponse[]; dismissed: TransactionResponse[] } {
  return {
    open: charges.filter((c) => !c.noReceiptNeeded),
    dismissed: charges.filter((c) => c.noReceiptNeeded),
  };
}

/** The receipt as the ledger just matched it, before Documents has caught up: the list shows it straight away. */
export function markMatched(r: ReceiptResponse, t: TransactionResponse, at: string = new Date().toISOString()): ReceiptResponse {
  return { ...r, matchedTransactionId: t.id, matchedPostedOn: t.postedOn, matchedDescription: t.description, matchedAt: at };
}

/** The receipt with its match taken off. */
export function markUnmatched(r: ReceiptResponse): ReceiptResponse {
  return { ...r, matchedTransactionId: null, matchedPostedOn: null, matchedDescription: null, matchedAt: null };
}

/** What a matched receipt's charge is, like "Sample Diner · Nov 12, 2026". */
export function matchedLabel(r: Pick<ReceiptResponse, 'matchedDescription' | 'matchedPostedOn'>): string {
  return [r.matchedDescription ?? 'Charge', formatDay(r.matchedPostedOn)].join(' · ');
}
