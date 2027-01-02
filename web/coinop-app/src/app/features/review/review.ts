/**
 * The review queue (#50): helpers for the "To review" page. What the intake worker read is only a suggestion; the owner
 * confirms it (with any edits), changes the kind or rejects it. The API checks everything again; these only prefill the form
 * and build the request.
 */

import type { ClientResponse } from '../../api/models/client-response';
import type { ConfirmReviewRequest } from '../../api/models/confirm-review-request';
import type { ContractDocumentBilling } from '../../api/models/contract-document-billing';
import type { ReviewItemResponse } from '../../api/models/review-item-response';
import type { VaultIntakeField } from '../../api/models/vault-intake-field';
import { intakeKindLabel } from '../inventory/inventory';
import { buildTerms, emptyTerms, type InvoiceCadence, type RetainerPeriod, type TermsInput } from '../worlds/worlds';

/** The kinds a document can be filed as, in the order the picker lists them. Never a personal ID: those are never read. */
export const REVIEW_KINDS: readonly string[] = ['Contract', 'W9', 'CertificateOfInsurance', 'Invoice', 'Receipt', 'BankStatement', 'Other'];

/** Same limit as the API. */
export const MAX_REVIEW_TITLE = 120;

/** The client picker's value for "a new client of the name typed". */
export const NEW_CLIENT = '';

export function reviewKindLabel(kind: string): string {
  return intakeKindLabel(kind);
}

/** What filing a kind does beyond Inventory, in plain words, or null. No tax or legal advice. */
export function kindHint(kind: string, arcade: boolean): string | null {
  switch (kind) {
    case 'Contract':
      return `Confirming starts a draft contract in ${arcade ? 'Worlds' : 'Clients'}. It is not signed: sign it there when it is.`;
    case 'Receipt':
      return `Filed here as a document only. To match it to a charge, upload it under ${arcade ? 'Tickets' : 'Receipts'}.`;
    case 'BankStatement':
      return `Filed here as a document only. To import its rows, use statement import under ${arcade ? 'Coins' : 'Money'}.`;
    default:
      return null;
  }
}

/** The value read for a field, or ''. */
export function fieldValue(fields: readonly VaultIntakeField[], name: string): string {
  return fields.find((f) => f.name === name)?.value ?? '';
}

const DAY = /^\d{4}-\d{2}-\d{2}$/;
const day = (v: string) => (DAY.test(v) ? v : '');

/** The title to prefill for a kind: from what was read, else the document's own title. */
export function titleFor(kind: string, fields: readonly VaultIntakeField[], current: string): string {
  const v = (name: string) => fieldValue(fields, name).trim();
  const join = (...parts: string[]) => parts.filter(Boolean).join(' ');
  let title = '';
  switch (kind) {
    case 'Contract':
      title = v('title') || v('clientName');
      break;
    case 'W9':
      title = v('businessName') || v('name') ? join('W-9', v('businessName') || v('name')) : '';
      break;
    case 'CertificateOfInsurance':
      title = v('insurer') || v('policyType') ? join('Certificate of insurance', v('insurer') || v('policyType')) : '';
      break;
    case 'Invoice':
      title = v('issuer') ? join('Invoice', v('issuer'), v('invoiceNumber')) : '';
      break;
    case 'Receipt':
      title = v('merchant') ? join('Receipt', v('merchant')) : '';
      break;
    case 'BankStatement':
      title = v('issuer') ? join('Statement', v('issuer'), monthOf(v('periodEnd'))) : '';
      break;
    case 'Other':
      title = v('title');
      break;
  }
  return (title || current).slice(0, MAX_REVIEW_TITLE);
}

/** "December 2026" for a statement's last day, or '' when it is not a day. */
function monthOf(iso: string): string {
  if (!DAY.test(iso)) return '';
  const [y, m] = iso.split('-').map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString('en-US', { month: 'long', year: 'numeric' });
}

/** The date on the document for a kind: signed, issued, started or dated. */
export function documentDateFor(kind: string, fields: readonly VaultIntakeField[]): string {
  const name: Record<string, string> = {
    Contract: 'startDate',
    W9: 'signedDate',
    CertificateOfInsurance: 'effectiveDate',
    Invoice: 'issueDate',
    Receipt: 'date',
    BankStatement: 'periodEnd',
    Other: 'documentDate',
  };
  return name[kind] ? day(fieldValue(fields, name[kind])) : '';
}

/** The expiry date for a kind: a certificate's or any other document's, else the one it already has. */
export function expiryFor(kind: string, fields: readonly VaultIntakeField[], current: string | null): string {
  const read = kind === 'CertificateOfInsurance' || kind === 'Other' ? day(fieldValue(fields, 'expiryDate')) : '';
  return read || current || '';
}

/** The billing terms read from a contract, as the terms editor holds them. Only what was read; the rest as Worlds starts it. */
export function termsFromFields(fields: readonly VaultIntakeField[]): TermsInput {
  const v = (name: string) => fieldValue(fields, name);
  const dollars = (cents: string) => (/^\d+$/.test(cents) ? (Number(cents) / 100).toFixed(2) : '');
  const terms = emptyTerms();
  const kind = v('billingKind');
  if (kind === 'Hourly') {
    terms.kind = 'Hourly';
    terms.rate = dollars(v('hourlyRateCents'));
    if (v('invoiceCadence') === 'BiWeekly' || v('invoiceCadence') === 'Monthly') terms.cadence = v('invoiceCadence') as InvoiceCadence;
  } else if (kind === 'Milestone') {
    terms.kind = 'Milestone';
    terms.milestones = [{ name: '', amount: '', dueDate: '' }];
  } else {
    terms.amount = dollars(v('amountCents'));
    if (v('retainerEvery') === 'Quarterly' || v('retainerEvery') === 'Monthly') terms.every = v('retainerEvery') as RetainerPeriod;
    if (/^\d+$/.test(v('dueDay'))) terms.dueDay = v('dueDay');
  }
  return terms;
}

/** The player's client with this name (ignoring case and spaces), for the client picker; else a new one. */
export function clientChoice(clients: readonly Pick<ClientResponse, 'id' | 'name'>[], name: string): string {
  const wanted = name.trim().toLowerCase();
  return (wanted && clients.find((c) => c.name.trim().toLowerCase() === wanted)?.id) || NEW_CLIENT;
}

/** What the review form holds. Dates are YYYY-MM-DD or ''. */
export interface ReviewInput {
  kind: string;
  title: string;
  documentDate: string;
  expiresOn: string;
  deadlines: { id: string; keep: boolean; title: string; dueOn: string }[];
  contract: {
    /** One of the player's clients, or NEW_CLIENT. */
    clientId: string;
    clientName: string;
    title: string;
    startDate: string;
    endDate: string;
    terms: TermsInput;
  };
}

/** The form as the item suggests it: every suggested deadline kept, and for a contract the terms read. */
export function prefill(item: ReviewItemResponse, clients: readonly Pick<ClientResponse, 'id' | 'name'>[] = []): ReviewInput {
  const f = item.fields;
  const kind = REVIEW_KINDS.includes(item.kind) ? item.kind : 'Other';
  const clientName = fieldValue(f, 'clientName');
  return {
    kind,
    title: titleFor(kind, f, item.title),
    documentDate: documentDateFor(kind, f),
    expiresOn: expiryFor(kind, f, item.expiresOn),
    deadlines: item.deadlines.map((d) => ({ id: d.id, keep: true, title: d.title, dueOn: d.dueOn })),
    contract: {
      clientId: clientChoice(clients, clientName),
      clientName,
      title: titleFor('Contract', f, item.title),
      startDate: day(fieldValue(f, 'startDate')),
      endDate: day(fieldValue(f, 'endDate')),
      terms: termsFromFields(f),
    },
  };
}

/** The confirmation to send, or the reason it can't be sent yet. Only the deadlines kept go; only a contract drafts one. */
export function buildConfirm(
  v: ReviewInput,
  clients: readonly Pick<ClientResponse, 'id' | 'name'>[],
): { body: ConfirmReviewRequest } | { error: string } {
  if (!REVIEW_KINDS.includes(v.kind)) return { error: 'Pick what kind of document it is.' };
  const title = v.title.trim();
  if (!title) return { error: 'Give the document a title.' };
  if (title.length > MAX_REVIEW_TITLE) return { error: `Keep the title to ${MAX_REVIEW_TITLE} characters.` };

  const deadlines = [];
  for (const d of v.deadlines.filter((x) => x.keep)) {
    if (!d.title.trim() || d.title.trim().length > MAX_REVIEW_TITLE) return { error: `Give every deadline you keep a title of up to ${MAX_REVIEW_TITLE} characters.` };
    if (!DAY.test(d.dueOn)) return { error: 'Give every deadline you keep a date.' };
    deadlines.push({ suggestionId: d.id, title: d.title.trim(), dueOn: d.dueOn });
  }

  let contract: ConfirmReviewRequest['contract'] = null;
  if (v.kind === 'Contract') {
    const c = v.contract;
    const picked = c.clientId === NEW_CLIENT ? null : clients.find((x) => x.id === c.clientId);
    const clientName = (picked?.name ?? c.clientName).trim();
    if (!clientName) return { error: 'Pick the client or name a new one.' };
    if (!c.title.trim()) return { error: 'Give the contract a title.' };
    if (!DAY.test(c.startDate)) return { error: 'Pick the day the contract starts.' };
    if (c.endDate && (!DAY.test(c.endDate) || c.endDate < c.startDate)) return { error: 'The end date is on or after the start date.' };
    const built = buildTerms(c.terms);
    if ('error' in built) return built;
    const t = built.terms;
    const billing: ContractDocumentBilling = {
      kind: t.kind,
      amountCents: t.amountCents ?? null,
      every: t.every ?? null,
      dueDay: t.dueDay ?? null,
      hourlyRateCents: t.hourlyRateCents ?? null,
      cadence: t.cadence ?? null,
      expectedHours: t.expectedHours ?? null,
      milestones: t.milestones ?? null,
    };
    contract = { clientId: picked?.id ?? null, clientName, title: c.title.trim(), startDate: c.startDate, endDate: c.endDate || null, billing };
  }

  return {
    body: {
      kind: v.kind,
      title,
      documentDate: DAY.test(v.documentDate) ? v.documentDate : null,
      expiresOn: DAY.test(v.expiresOn) ? v.expiresOn : null,
      deadlines,
      contract,
    },
  };
}

/** What confirming did, in words: "Filed Sample contract: 1 deadline added to Levels, draft contract started in Worlds." */
export function confirmedMessage(title: string, deadlines: number, contract: boolean, arcade: boolean): string {
  const parts = [];
  if (deadlines > 0) parts.push(`${deadlines === 1 ? '1 deadline' : `${deadlines} deadlines`} added to ${arcade ? 'Levels' : 'Deadlines'}`);
  if (contract) parts.push(`draft contract started in ${arcade ? 'Worlds' : 'Clients'}`);
  return `Filed ${title}` + (parts.length ? `: ${parts.join(', ')}.` : '.');
}

/** "3 documents to review", for Home. */
export function reviewCountLabel(count: number): string {
  return count === 1 ? '1 document to review' : `${count} documents to review`;
}
