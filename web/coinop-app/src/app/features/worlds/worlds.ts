/** Worlds (#38): helpers for the clients and contracts page. The API owns the rules; these only label and build requests. */

import type { BillingKind } from '../../api/models/billing-kind';
import type { BillingTerms } from '../../api/models/billing-terms';
import type { ContractHistoryEntry } from '../../api/models/contract-history-entry';
import type { ContractStatus } from '../../api/models/contract-status';
import type { DepositResponse } from '../../api/models/deposit-response';
import type { ExpectedPaymentResponse } from '../../api/models/expected-payment-response';
import type { ExpectedPaymentStatus } from '../../api/models/expected-payment-status';
import type { InvoiceCadence as ApiInvoiceCadence } from '../../api/models/invoice-cadence';
import type { RetainerPeriod as ApiRetainerPeriod } from '../../api/models/retainer-period';
import { formatCents, formatDay, parseDollars } from '../lives/money';

/** The generated types allow null (the fields are optional in the terms); a chosen value never is. */
export type RetainerPeriod = NonNullable<ApiRetainerPeriod>;
export type InvoiceCadence = NonNullable<ApiInvoiceCadence>;

export const BILLING_KINDS: readonly BillingKind[] = ['Retainer', 'Hourly', 'Milestone'];
export const RETAINER_PERIODS: readonly RetainerPeriod[] = ['Monthly', 'Quarterly'];
export const CADENCES: readonly InvoiceCadence[] = ['Monthly', 'BiWeekly'];

export const KIND_LABEL: Record<BillingKind, string> = { Retainer: 'Retainer', Hourly: 'Hourly', Milestone: 'Milestones' };
export const PERIOD_LABEL: Record<RetainerPeriod, string> = { Monthly: 'monthly', Quarterly: 'quarterly' };
export const CADENCE_LABEL: Record<InvoiceCadence, string> = { Monthly: 'monthly', BiWeekly: 'every two weeks' };

export const STATUS_PILL: Record<ContractStatus, string> = { Draft: 'pill-warn', Active: 'pill-good', Ended: 'pill-idle' };

/** Expected payments (#39): the statuses, in the order the filter offers them, and their pills. */
export const PAYMENT_STATUSES: readonly ExpectedPaymentStatus[] = ['Expected', 'Overdue', 'Received', 'Waived'];
export const PAYMENT_PILL: Record<ExpectedPaymentStatus, string> = {
  Expected: 'pill-warn',
  Overdue: 'pill-crit',
  Received: 'pill-good',
  Waived: 'pill-idle',
};

/** An expected payment's amount: "$2,500.00", "est. $3,000.00" for an hourly estimate, "Not estimated" without expected hours. */
export function paymentAmountLabel(p: ExpectedPaymentResponse): string {
  if (!p.isEstimate) return formatCents(p.amountCents);
  return p.amountCents > 0 ? `est. ${formatCents(p.amountCents)}` : 'Not estimated';
}

/** Whether the invoiced amount can still be set or the payment waived: not once it is received or waived. */
export function paymentOpen(p: ExpectedPaymentResponse): boolean {
  return p.status === 'Expected' || p.status === 'Overdue';
}

/** Payment matching (#40): a deposit in a line, "Mar 2, 2027 · ACH SAMPLE CLIENT · $2,500.00". */
export function depositLabel(d: DepositResponse): string {
  return `${formatDay(d.postedOn)} · ${d.description || 'Deposit'} · ${formatCents(d.amountCents)}`;
}

/** What a payment has received so far: "" when nothing, "Part received $1,000.00, $1,500.00 to go", or "Received $2,500.00 on Mar 2, 2027". */
export function receivedLabel(p: ExpectedPaymentResponse): string {
  if (p.status === 'Received') return `Received ${formatCents(p.receivedCents)}${p.receivedOn ? ` on ${formatDay(p.receivedOn)}` : ''}`;
  if (p.receivedCents > 0) {
    const rest = p.isEstimate && p.amountCents === 0 ? '' : `, ${formatCents(p.remainingCents)} to go`;
    return `Part received ${formatCents(p.receivedCents)}${rest}`;
  }
  return '';
}

/** Hourly rate times expected hours, in cents; null without expected hours. Retainers bring their amount. */
export function periodEstimate(t: BillingTerms): number | null {
  if (t.kind === 'Retainer') return t.amountCents ?? null;
  if (t.kind === 'Hourly' && t.hourlyRateCents != null && t.expectedHours != null) return t.hourlyRateCents * t.expectedHours;
  return null;
}

/**
 * The terms in a line: "$2,500.00 monthly, due on day 1", "$150.00 an hour, invoiced monthly, about 20 hours (est. $3,000.00)",
 * "2 milestones: Design $2,000.00 Mar 1, 2027; Launch $4,000.00 Jun 1, 2027".
 */
export function termsLabel(t: BillingTerms): string {
  switch (t.kind) {
    case 'Retainer':
      return `${formatCents(t.amountCents ?? 0)} ${PERIOD_LABEL[t.every ?? 'Monthly']}, due on day ${t.dueDay ?? 1}`;
    case 'Hourly': {
      const base = `${formatCents(t.hourlyRateCents ?? 0)} an hour, invoiced ${CADENCE_LABEL[t.cadence ?? 'Monthly']}`;
      const estimate = periodEstimate(t);
      return t.expectedHours != null && estimate != null
        ? `${base}, about ${t.expectedHours} hour${t.expectedHours === 1 ? '' : 's'} (est. ${formatCents(estimate)})`
        : base;
    }
    default: {
      const list = t.milestones ?? [];
      const each = list.map((m) => `${m.name} ${formatCents(m.amountCents)} ${formatDay(m.dueDate)}`).join('; ');
      return `${list.length} milestone${list.length === 1 ? '' : 's'}: ${each}`;
    }
  }
}

/** One line of a contract's history, e.g. "Renewed to Dec 31, 2028, new terms: $150.00 an hour, invoiced monthly". */
export function historyLabel(h: ContractHistoryEntry): string {
  const terms = h.terms ? termsLabel(h.terms) : '';
  switch (h.change) {
    case 'Drafted':
      return `Drafted${h.note ? ` "${h.note}"` : ''}, starting ${formatDay(h.on)}: ${terms}`;
    case 'Signed':
      return `Signed on ${formatDay(h.on)}`;
    case 'RateChanged':
      return `New terms from ${formatDay(h.on)}: ${terms}`;
    case 'Renewed':
      return `Renewed to ${formatDay(h.on)}${terms ? `, new terms: ${terms}` : ''}`;
    default:
      return `Ended on ${formatDay(h.on)}${h.note ? `: ${h.note}` : ''}`;
  }
}

/** "Jan 1, 2027 – Dec 31, 2027", or "from Jan 1, 2027" when it has no end date. */
export function termLabel(start: string, end: string | null | undefined): string {
  return end ? `${formatDay(start)} – ${formatDay(end)}` : `from ${formatDay(start)}`;
}

/** Payer names typed one per line or comma-separated: trimmed, blanks dropped. */
export function parsePayerNames(text: string): string[] {
  return text
    .split(/[\n,]/)
    .map((s) => s.trim())
    .filter((s) => s.length > 0);
}

/** What the terms editor holds. Amounts are typed as dollars. */
export interface TermsInput {
  kind: BillingKind;
  amount: string;
  every: RetainerPeriod;
  dueDay: string;
  rate: string;
  cadence: InvoiceCadence;
  expectedHours: string;
  milestones: { name: string; amount: string; dueDate: string }[];
}

export function emptyTerms(): TermsInput {
  return { kind: 'Retainer', amount: '', every: 'Monthly', dueDay: '1', rate: '', cadence: 'Monthly', expectedHours: '', milestones: [] };
}

/** The editor's values for existing terms, so a rate change starts from what is in force. */
export function termsToInput(t: BillingTerms): TermsInput {
  const dollars = (c: number | null | undefined) => (c == null ? '' : (c / 100).toFixed(2));
  return {
    kind: t.kind,
    amount: dollars(t.amountCents),
    every: t.every ?? 'Monthly',
    dueDay: String(t.dueDay ?? 1),
    rate: dollars(t.hourlyRateCents),
    cadence: t.cadence ?? 'Monthly',
    expectedHours: t.expectedHours == null ? '' : String(t.expectedHours),
    milestones: (t.milestones ?? []).map((m) => ({ name: m.name, amount: dollars(m.amountCents), dueDate: m.dueDate })),
  };
}

const WHOLE = /^\d+$/;

/** The terms to send, or the reason they can't be sent yet. Only the kind's own fields go. */
export function buildTerms(v: TermsInput): { terms: BillingTerms } | { error: string } {
  switch (v.kind) {
    case 'Retainer': {
      const amount = parseDollars(v.amount);
      if (amount === null || amount <= 0) return { error: 'Enter the retainer amount.' };
      const day = Number(v.dueDay);
      if (!WHOLE.test(v.dueDay.trim()) || day < 1 || day > 31) return { error: 'Pick the day of the month it is due, 1 to 31.' };
      return { terms: { kind: 'Retainer', amountCents: amount, every: v.every, dueDay: day } };
    }
    case 'Hourly': {
      const rate = parseDollars(v.rate);
      if (rate === null || rate <= 0) return { error: 'Enter the rate per hour.' };
      const hours = v.expectedHours.trim();
      if (hours && (!WHOLE.test(hours) || Number(hours) < 1)) return { error: 'Expected hours are a whole number, or leave them out.' };
      return { terms: { kind: 'Hourly', hourlyRateCents: rate, cadence: v.cadence, expectedHours: hours ? Number(hours) : null } };
    }
    default: {
      if (v.milestones.length === 0) return { error: 'Add at least one milestone.' };
      const milestones = [];
      for (const [i, m] of v.milestones.entries()) {
        const amount = parseDollars(m.amount);
        if (!m.name.trim() || amount === null || amount <= 0 || !m.dueDate) return { error: `Fill in milestone ${i + 1}: name, amount and due date.` };
        milestones.push({ name: m.name.trim(), amountCents: amount, dueDate: m.dueDate });
      }
      return { terms: { kind: 'Milestone', milestones } };
    }
  }
}

type Problem = { title?: string; errors?: Record<string, string[]> };

/**
 * The API's own words for a refusal: the first validation message, or the problem's title. A call with no response body
 * (delete) gets the problem as text, so that is read too.
 */
export function problemText(e: unknown, fallback: string): string {
  let err = (e as { error?: Problem | string } | null)?.error;
  if (typeof err === 'string') {
    try {
      err = JSON.parse(err) as Problem;
    } catch {
      err = undefined;
    }
  }
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}

/** The same day a year on (Feb 29 becomes Feb 28), as YYYY-MM-DD. */
export function yearAfter(day: string): string {
  const [y, m, d] = day.split('-').map(Number);
  const last = new Date(y + 1, m, 0).getDate();
  return `${y + 1}-${String(m).padStart(2, '0')}-${String(Math.min(d, last)).padStart(2, '0')}`;
}

/** The next day, as YYYY-MM-DD (a renewal's new terms apply from the day after the old end date). */
export function dayAfter(day: string): string {
  const [y, m, d] = day.split('-').map(Number);
  const next = new Date(Date.UTC(y, m - 1, d + 1));
  return next.toISOString().slice(0, 10);
}
