import { ReceiptResponse } from '../../api/models/receipt-response';
import {
  checkDraft,
  draftFrom,
  formatConfidence,
  formatSize,
  formatTotal,
  inReviewQueue,
  MAX_RECEIPT_BYTES,
  precheck,
  receiptKind,
  STATUS_LABEL,
  statusPill,
} from './receipts';

describe('receipt helpers', () => {
  it('names each allowed type and passes others through', () => {
    expect(receiptKind('image/jpeg')).toBe('JPEG photo');
    expect(receiptKind('image/heic')).toBe('HEIC photo');
    expect(receiptKind('application/pdf')).toBe('PDF');
    expect(receiptKind('text/html')).toBe('Email message');
    expect(receiptKind('text/plain')).toBe('Email text');
    expect(receiptKind('image/webp')).toBe('image/webp');
  });

  it('formats sizes', () => {
    expect(formatSize(812)).toBe('812 B');
    expect(formatSize(4300)).toBe('4.2 KB');
    expect(formatSize(3.1 * 1024 * 1024)).toBe('3.1 MB');
  });

  it('refuses empty and too big files before uploading', () => {
    expect(precheck({ size: 0 })).toBe('That file is empty.');
    expect(precheck({ size: MAX_RECEIPT_BYTES + 1 })).toBe('The file is too big (15 MB at most).');
    expect(precheck({ size: MAX_RECEIPT_BYTES })).toBeNull();
    expect(precheck({ size: 1 })).toBeNull();
  });
});

describe('receipt review helpers (#19)', () => {
  const base: ReceiptResponse = {
    id: 'r1',
    entityId: 'e1',
    fileName: 'lunch.jpg',
    contentType: 'image/jpeg',
    length: 10,
    source: 'Upload',
    status: 'NeedsReview',
    uploadedAt: '2026-12-25T10:00:00Z',
    fileUrl: '/api/documents/receipts/r1/file',
    merchant: 'Sample Cafe',
    purchaseDate: '2026-12-24',
    totalCents: 1250,
    currency: 'USD',
    confidence: 0.874,
    readNote: null,
    readAt: '2026-12-25T10:00:05Z',
    confirmedAt: null,
    matchedTransactionId: null,
    matchedPostedOn: null,
    matchedDescription: null,
    matchedAt: null,
  };

  it('labels each status and keeps only waiting receipts in the queue', () => {
    expect(STATUS_LABEL.New).toBe('reading…');
    expect(STATUS_LABEL.NeedsManualEntry).toBe('enter by hand');
    expect(statusPill('NeedsReview')).toBe('pill-warn');
    expect(statusPill('Confirmed')).toBe('pill-good');
    expect(statusPill('New')).toBe('pill-idle');
    expect(inReviewQueue({ status: 'NeedsReview' })).toBe(true);
    expect(inReviewQueue({ status: 'NeedsManualEntry' })).toBe(true);
    expect(inReviewQueue({ status: 'New' })).toBe(false);
    expect(inReviewQueue({ status: 'Confirmed' })).toBe(false);
  });

  it('shows how sure the reader was', () => {
    expect(formatConfidence(0.874)).toBe('87% sure');
    expect(formatConfidence(null)).toBe('');
  });

  it('fills the form with the suggestion, or leaves it empty', () => {
    expect(draftFrom(base)).toEqual({ merchant: 'Sample Cafe', date: '2026-12-24', amount: '12.50', currency: 'USD' });
    expect(draftFrom({ ...base, merchant: null, purchaseDate: null, totalCents: null, currency: null })).toEqual({
      merchant: '',
      date: '',
      amount: '',
      currency: 'USD',
    });
  });

  it('checks the figures before sending them', () => {
    const ok = { merchant: ' Sample Cafe ', date: '2026-12-24', amount: '$1,012.5', currency: 'eur' };
    expect(checkDraft(ok)).toEqual({ request: { merchant: 'Sample Cafe', date: '2026-12-24', totalCents: 101250, currency: 'EUR' } });
    expect(checkDraft({ ...ok, merchant: ' ' })).toEqual({ error: 'Enter the merchant.' });
    expect(checkDraft({ ...ok, date: '' })).toEqual({ error: 'Enter the receipt date.' });
    expect(checkDraft({ ...ok, amount: 'twelve' })).toEqual({ error: 'Enter the total, like 12.50.' });
    expect(checkDraft({ ...ok, currency: 'dollars' })).toEqual({ error: 'Use a three-letter currency code, such as USD.' });
    expect(checkDraft({ ...ok, currency: '' })).toEqual({ request: { merchant: 'Sample Cafe', date: '2026-12-24', totalCents: 101250, currency: 'USD' } });
  });

  it('formats a total in its own currency', () => {
    expect(formatTotal(1250, 'USD')).toBe('$12.50');
    expect(formatTotal(800, 'EUR')).toBe('€8.00');
    expect(formatTotal(null, 'USD')).toBe('—');
  });
});
