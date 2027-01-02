/** Made-up module answers for the "Needs you this week" tests. */
import type { AtRiskLife } from '../api/models/at-risk-life';
import type { CalendarEntryResponse } from '../api/models/calendar-entry-response';
import type { ClientProgressResponse } from '../api/models/client-progress-response';
import type { OverduePaymentResponse } from '../api/models/overdue-payment-response';
import type { RenewalCalendarResponse } from '../api/models/renewal-calendar-response';
import type { DeadlineResponse } from '../api/models/deadline-response';
import type { ReceiptResponse } from '../api/models/receipt-response';
import type { TransactionResponse } from '../api/models/transaction-response';
import type { VaultDocumentResponse } from '../api/models/vault-document-response';

export function deadline(id: string, daysLeft: number | null, extra: Partial<DeadlineResponse> = {}): DeadlineResponse {
  return {
    id, title: `Level ${id}`, entityId: 'b', daysLeft, dueDate: '2027-01-05', status: 'Open', kind: 'Filing', recurrence: 'None',
    isBoss: false, notes: null, completedOn: null, previousId: null, reminder: null, sourceId: null, sourceModule: null, ...extra,
  };
}

export function vaultDoc(id: string, expiry: VaultDocumentResponse['expiry'], daysToExpiry: number | null): VaultDocumentResponse {
  return {
    id, title: `Doc ${id}`, entityId: 'b', expiry, daysToExpiry, expiresOn: null, contentType: 'application/pdf', createdAt: '2026-01-01',
    fileName: 'a.pdf', fileUrl: '/f', holderLabel: null, isIdDocument: false, length: 1, powerUpPosition: null, type: 'Other',
    version: 1, versionUploadedAt: '2026-01-01', versions: [], intakeStatus: null, intakeNote: null,
    intakeKind: null, intakeKindConfidence: null, intakeFields: [], intakeDeadlines: [], documentDate: null,
  } as VaultDocumentResponse;
}

export function life(id: string, drained: boolean, renewsInDays: number | null, priceCents = 1200): AtRiskLife {
  return { id, vendor: `Vendor ${id}`, drained, renewsInDays, priceCents, billingCycle: 'Monthly', nextBillDate: '2027-01-02', plan: null };
}

export function receipt(id: string, status: ReceiptResponse['status']): ReceiptResponse {
  return { id, status } as ReceiptResponse;
}

/** A charge on the ledger's receipt to-do list; one marked as needing no receipt doesn't count. */
export function charge(id: string, noReceiptNeeded = false): TransactionResponse {
  return { id, amountCents: -1000, noReceiptNeeded } as TransactionResponse;
}

/** Worlds (#41): an overdue expected payment. */
export function overdue(id: string, label: string, daysOverdue: number, remainingCents = 100000, isEstimate = false): OverduePaymentResponse {
  return { id, contractId: 'k1', contractTitle: 'Sample retainer', label, dueDate: '2026-12-01', remainingCents, isEstimate, daysOverdue };
}

/** A client's progress with only its overdue payments filled in: the panel reads nothing else. */
export function clientProgress(clientName: string, list: OverduePaymentResponse[]): ClientProgressResponse {
  return { clientName, overdue: list } as ClientProgressResponse;
}

export function calendarEntry(contractId: string, daysLeft: number, extra: Partial<CalendarEntryResponse> = {}): CalendarEntryResponse {
  return {
    date: '2027-01-05', daysLeft, kind: 'ContractEnds', contractId, clientId: 'c1', clientName: 'Sample Client', contractTitle: `Contract ${contractId}`,
    label: `Contract ${contractId}`, amountCents: null, canRenew: true, ...extra,
  };
}

export function calendar(entries: CalendarEntryResponse[]): RenewalCalendarResponse {
  return { from: '2026-12-30', to: '2027-12-30', entries };
}
