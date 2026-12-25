/** Receipts (#17): helpers for the upload page. The API checks every file by its content; these only save a wasted upload. */

import type { ConfirmReceiptRequest } from '../../api/models/confirm-receipt-request';
import type { ReceiptResponse } from '../../api/models/receipt-response';
import type { ReceiptStatus } from '../../api/models/receipt-status';
import { centsToInput, parseDollars } from '../lives/money';

/** Same limit as the API. */
export const MAX_RECEIPT_BYTES = 15 * 1024 * 1024;

/** For the file picker. Extensions too: some systems give HEIC files no type. */
export const RECEIPT_ACCEPT = 'image/jpeg,image/png,image/heic,image/heif,application/pdf,.jpg,.jpeg,.png,.heic,.heif,.pdf';

const KIND: Record<string, string> = {
  'image/jpeg': 'JPEG photo',
  'image/png': 'PNG image',
  'image/heic': 'HEIC photo',
  'image/heif': 'HEIF photo',
  'application/pdf': 'PDF',
  // Picked up from email with no attachment (#18): the message itself.
  'text/html': 'Email message',
  'text/plain': 'Email text',
};

/** What the file is, in words. */
export function receiptKind(contentType: string): string {
  return KIND[contentType] ?? contentType;
}

/** A file size the way people read it: 812 B, 4.2 KB, 3.1 MB. */
export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

/** Why a picked file cannot be sent, or null when it may be. */
export function precheck(file: { size: number }): string | null {
  if (file.size === 0) return 'That file is empty.';
  if (file.size > MAX_RECEIPT_BYTES) return 'The file is too big (15 MB at most).';
  return null;
}

/** An upload time in the viewer's own time zone, like "Dec 25, 2026, 3:04 PM". */
export function formatUploaded(at: string): string {
  return new Date(at).toLocaleString('en-US', { dateStyle: 'medium', timeStyle: 'short' });
}

// Reading (#19): the intake worker reads merchant, date and total; the owner confirms or corrects them.

export const STATUS_LABEL: Record<ReceiptStatus, string> = {
  New: 'reading…',
  NeedsReview: 'needs review',
  NeedsManualEntry: 'enter by hand',
  Confirmed: 'confirmed',
};

/** The pill class for a status: work waiting for the owner stands out. */
export function statusPill(status: ReceiptStatus): string {
  if (status === 'NeedsReview' || status === 'NeedsManualEntry') return 'pill-warn';
  if (status === 'Confirmed') return 'pill-good';
  return 'pill-idle';
}

/** In the review queue: read and waiting for the owner, or not readable at all. */
export function inReviewQueue(r: Pick<ReceiptResponse, 'status'>): boolean {
  return r.status === 'NeedsReview' || r.status === 'NeedsManualEntry';
}

/** How sure the reader was, like "87% sure", or an empty string when it was not read automatically. */
export function formatConfidence(confidence: number | null | undefined): string {
  return confidence == null ? '' : `${Math.round(confidence * 100)}% sure`;
}

/** The figures as they are edited in the review form. */
export interface ReceiptDraft {
  merchant: string;
  date: string;
  amount: string;
  currency: string;
}

/** The form, filled in with what the reader suggested (or what was confirmed before). */
export function draftFrom(r: ReceiptResponse): ReceiptDraft {
  return {
    merchant: r.merchant ?? '',
    date: r.purchaseDate ?? '',
    amount: r.totalCents == null ? '' : centsToInput(r.totalCents),
    currency: r.currency ?? 'USD',
  };
}

/** The request to send, or the first problem to show. The API checks it all again. */
export function checkDraft(d: ReceiptDraft): { request: ConfirmReceiptRequest } | { error: string } {
  const merchant = d.merchant.trim();
  if (!merchant) return { error: 'Enter the merchant.' };
  if (!/^\d{4}-\d{2}-\d{2}$/.test(d.date)) return { error: 'Enter the receipt date.' };
  const cents = parseDollars(d.amount);
  if (cents === null) return { error: 'Enter the total, like 12.50.' };
  const currency = d.currency.trim().toUpperCase() || 'USD';
  if (!/^[A-Z]{3}$/.test(currency)) return { error: 'Use a three-letter currency code, such as USD.' };
  return { request: { merchant, date: d.date, totalCents: cents, currency } };
}

/** A total in its currency, like "$12.50" or "€8.00". */
export function formatTotal(cents: number | null | undefined, currency: string | null | undefined): string {
  if (cents == null) return '—';
  const code = currency ?? 'USD';
  try {
    return new Intl.NumberFormat('en-US', { style: 'currency', currency: code }).format(cents / 100);
  } catch {
    return `${(cents / 100).toFixed(2)} ${code}`;
  }
}
