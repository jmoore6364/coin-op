import { ReceiptResponse } from '../../api/models/receipt-response';
import { TransactionResponse } from '../../api/models/transaction-response';
import { daysLabel, markMatched, markUnmatched, matchedLabel, splitCharges, windowLabel } from './matching';

function charge(id: string, noReceiptNeeded = false): TransactionResponse {
  return {
    id,
    accountId: 'a',
    accountName: 'Everyday card',
    accountLast4: '4242',
    entityId: 'e',
    homeEntityId: 'e',
    postedOn: '2026-11-12',
    period: '2026-11',
    description: 'Sample Diner',
    amountCents: -1250,
    lines: [],
    noReceiptNeeded,
  };
}

const receipt: ReceiptResponse = {
  id: 'r',
  entityId: 'e',
  fileName: 'lunch.png',
  contentType: 'image/png',
  length: 10,
  source: 'Upload',
  status: 'Confirmed',
  uploadedAt: '2026-11-11T10:00:00Z',
  fileUrl: '/api/documents/receipts/r/file',
  merchant: 'Sample Diner',
  purchaseDate: '2026-11-11',
  totalCents: 1250,
  currency: 'USD',
  confidence: null,
  readNote: null,
  readAt: null,
  confirmedAt: '2026-11-11T10:00:00Z',
  matchedTransactionId: null,
  matchedPostedOn: null,
  matchedDescription: null,
  matchedAt: null,
};

describe('receipt matching helpers', () => {
  it('words how far a charge posted from the receipt date', () => {
    expect(daysLabel(0)).toBe('same day');
    expect(daysLabel(1)).toBe('1 day later');
    expect(daysLabel(3)).toBe('3 days later');
    expect(daysLabel(-1)).toBe('1 day before');
  });

  it('words the suggestion window', () => {
    expect(windowLabel(0, 5)).toBe('posted on the receipt date or up to 5 days after');
    expect(windowLabel(2, 7)).toBe('posted from 2 days before to 7 days after the receipt date');
  });

  it('splits the charges into open and dismissed', () => {
    const { open, dismissed } = splitCharges([charge('1'), charge('2', true), charge('3')]);
    expect(open.map((c) => c.id)).toEqual(['1', '3']);
    expect(dismissed.map((c) => c.id)).toEqual(['2']);
  });

  it('marks a receipt matched and unmatched', () => {
    const matched = markMatched(receipt, charge('t'), '2026-12-25T00:00:00Z');
    expect(matched.matchedTransactionId).toBe('t');
    expect(matched.matchedPostedOn).toBe('2026-11-12');
    expect(matchedLabel(matched)).toBe('Sample Diner · Nov 12, 2026');
    const back = markUnmatched(matched);
    expect(back.matchedTransactionId).toBeNull();
    expect(back.matchedDescription).toBeNull();
  });
});
