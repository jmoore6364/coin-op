/** Inventory (#25): helpers for the document vault page. The API checks every file by its content; these only save a wasted upload. */

import type { VaultAuditAction } from '../../api/models/vault-audit-action';
import type { VaultDocumentType } from '../../api/models/vault-document-type';
import type { VaultExpiryState } from '../../api/models/vault-expiry-state';
import type { VaultIntakeStatus } from '../../api/models/vault-intake-status';
import type { VaultShareLinkState } from '../../api/models/vault-share-link-state';
import { formatCents, formatDay } from '../lives/money';

/** Same limit as the API. */
export const MAX_VAULT_BYTES = 25 * 1024 * 1024;

/** For the file picker: PDF, PNG, JPEG and Word, Excel or PowerPoint files. */
export const VAULT_ACCEPT = [
  'application/pdf',
  'image/png',
  'image/jpeg',
  'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
  'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
  'application/vnd.openxmlformats-officedocument.presentationml.presentation',
  'application/msword',
  'application/vnd.ms-excel',
  'application/vnd.ms-powerpoint',
  '.pdf,.png,.jpg,.jpeg,.docx,.xlsx,.pptx,.doc,.xls,.ppt',
].join(',');

/** Every type, in the order the picker lists them: the vendor-packet ones first. */
export const VAULT_TYPES: readonly VaultDocumentType[] = [
  'W9',
  'CertificateOfInsurance',
  'GoodStanding',
  'Formation',
  'Agreement',
  'Contract',
  'License',
  'Passport',
  'DriversLicense',
  'StateId',
  'GovernmentId',
  'Other',
];

export const TYPE_LABEL: Record<VaultDocumentType, string> = {
  W9: 'W-9',
  CertificateOfInsurance: 'Certificate of insurance',
  GoodStanding: 'Good standing',
  Formation: 'Formation',
  Agreement: 'Agreement',
  Contract: 'Contract',
  License: 'License',
  Passport: 'Passport',
  DriversLicense: "Driver's license",
  StateId: 'State ID',
  GovernmentId: 'Other government ID',
  Other: 'Other',
};

// Personal ID documents (#30). Only the file, its title, an optional holder and the expiry date are kept: never the ID number.
// The API checks all of this again; these only say so before an upload or a link is wasted.

const ID_TYPES: ReadonlySet<VaultDocumentType> = new Set<VaultDocumentType>(['Passport', 'DriversLicense', 'StateId', 'GovernmentId']);

/** Whether documents of this type are personal ID documents (same list as the API). */
export function isIdType(type: VaultDocumentType | '' | null | undefined): boolean {
  return !!type && ID_TYPES.has(type);
}

/** Same limits as the API: an ID document's link lasts 24 hours (1 day), and a holder 60 characters. */
export const ID_LINK_HOURS = 24;
export const MAX_HOLDER = 60;

export const ID_NUMBER_IN_TITLE = 'Leave the ID number out of the title. Coin-Op keeps only the file and its expiry date, never the number.';
export const ID_NUMBER_IN_HOLDER = 'Leave the ID number out of the holder. A name or a word like Owner is enough.';

const DATE = /\b(?:\d{4}[-./]\d{1,2}[-./]\d{1,2}|\d{1,2}[-./]\d{1,2}[-./]\d{2,4})\b/g;
const DIGIT_RUN = /\d(?:[\s.\-]?\d){5,}/;
const LETTERED_NUMBER = /(?<![A-Za-z])[A-Za-z]{1,3}[\s\-]?\d{5,}/;

/**
 * Whether the text looks like it holds an ID number, by the API's rule: 6 or more digits in a run (spaces, dots or dashes
 * between them included), or 1 to 3 letters right before 5 or more digits. Dates are left out first.
 */
export function looksLikeIdNumber(text: string | null | undefined): boolean {
  if (!text?.trim()) return false;
  const withoutDates = text.replace(DATE, ' ');
  return DIGIT_RUN.test(withoutDates) || LETTERED_NUMBER.test(withoutDates);
}

const KIND: Record<string, string> = {
  'application/pdf': 'PDF',
  'image/png': 'PNG image',
  'image/jpeg': 'JPEG image',
  'application/vnd.openxmlformats-officedocument.wordprocessingml.document': 'Word',
  'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet': 'Excel',
  'application/vnd.openxmlformats-officedocument.presentationml.presentation': 'PowerPoint',
  'application/msword': 'Word',
  'application/vnd.ms-excel': 'Excel',
  'application/vnd.ms-powerpoint': 'PowerPoint',
};

/** What the file is, in words. */
export function fileKind(contentType: string): string {
  return KIND[contentType] ?? contentType;
}

/** Why a picked file cannot be sent, or null when it may be. */
export function precheckDocument(file: { size: number } | null): string | null {
  if (!file) return 'Choose a file.';
  if (file.size === 0) return 'That file is empty.';
  if (file.size > MAX_VAULT_BYTES) return 'The file is too big (25 MB at most).';
  return null;
}

// Expiring items (#29). The API says where each document stands (it knows the day); these only put it in words.

/** Same number as the API: a document is expiring this many days before its expiry date, and expired after it. */
export const EXPIRING_DAYS = 30;

/** Whether the document wants a new version or a new date: it is expiring or has expired. */
export function needsRefresh(state: VaultExpiryState): boolean {
  return state === 'Expiring' || state === 'Expired';
}

/** The pill class for an expiry: run out is critical; running out is a warning that flashes until refreshed. */
export function expiryPill(state: VaultExpiryState): string {
  if (state === 'Expired') return 'pill-crit';
  if (state === 'Expiring') return 'pill-warn pill-flash';
  return 'pill-idle';
}

/** The badge's words: "expired", "expires today", "expires in 12 days". */
export function expiryLabel(state: VaultExpiryState, daysToExpiry: number | null | undefined): string {
  if (state === 'Expired') return 'expired';
  if (state === 'Expiring') {
    if (daysToExpiry === 0) return 'expires today';
    if (daysToExpiry === 1) return 'expires tomorrow';
    return daysToExpiry == null ? 'expires soon' : `expires in ${daysToExpiry} days`;
  }
  return state === 'None' ? 'no expiry' : 'current';
}

/** How many of the documents are expiring and how many have expired: counts of documents, never money. */
export function expiryCounts(documents: readonly { expiry: VaultExpiryState }[]): { expiring: number; expired: number } {
  let expiring = 0;
  let expired = 0;
  for (const d of documents) {
    if (d.expiry === 'Expiring') expiring++;
    else if (d.expiry === 'Expired') expired++;
  }
  return { expiring, expired };
}

// Share links and the audit log (#26).

/** Same limits as the API: 7 days unless the owner picks another, 30 at most. */
export const DEFAULT_LINK_DAYS = 7;
export const MAX_LINK_DAYS = 30;

/** Why the lifetime cannot be used, or null when it can. */
export function precheckLinkDays(days: number | null | undefined): string | null {
  if (days == null || !Number.isInteger(days) || days < 1 || days > MAX_LINK_DAYS) return `A link can last 1 to ${MAX_LINK_DAYS} days.`;
  return null;
}

/** The full address to hand out: the API gives the path, the app's own origin goes in front. */
export function shareUrl(origin: string, path: string): string {
  return origin.replace(/\/+$/, '') + path;
}

export const LINK_STATE_LABEL: Record<VaultShareLinkState, string> = {
  Active: 'active',
  Expired: 'expired',
  Revoked: 'revoked',
};

export function linkStatePill(state: VaultShareLinkState): string {
  if (state === 'Active') return 'pill-good';
  if (state === 'Revoked') return 'pill-crit';
  return 'pill-idle';
}

export const AUDIT_LABEL: Record<VaultAuditAction, string> = {
  Uploaded: 'Uploaded',
  NewVersion: 'New version',
  Viewed: 'Downloaded',
  LinkCreated: 'Link created',
  LinkOpened: 'Opened through a link',
  LinkRevoked: 'Link revoked',
  Sent: 'Sent',
  ExpiryChanged: 'Expiry date changed',
  Deleted: 'Deleted',
  Filed: 'Filed from review',
  ReadingRejected: 'What was read rejected',
};

/** Who did it: the owner's user id, or "link" for a download through a share link. */
export function actorLabel(actor: string): string {
  return actor === 'link' ? 'someone with the link' : actor;
}

/** Which version a link or entry is about: a pinned number, or the current one. */
export function versionLabel(version: number | null | undefined): string {
  return version == null ? 'current version' : `v${version}`;
}

// Power-ups (#27).

/** Same limit as the API. */
export const MAX_POWER_UPS = 12;

/** The pinned documents, in the owner's order. */
export function powerUpsOf<T extends { powerUpPosition: number | null }>(documents: readonly T[]): T[] {
  return documents.filter((d) => d.powerUpPosition != null).sort((a, b) => a.powerUpPosition! - b.powerUpPosition!);
}

/** The list with each document's place among the power-ups the API gave back after a pin, move or unpin. */
export function applyPowerUps<T extends { id: string; powerUpPosition: number | null }>(
  documents: readonly T[],
  powerUps: readonly { id: string }[],
): T[] {
  const position = new Map(powerUps.map((p, i) => [p.id, i]));
  return documents.map((d) => {
    const next = position.get(d.id) ?? null;
    return d.powerUpPosition === next ? d : { ...d, powerUpPosition: next };
  });
}

// AI intake (#47). Every upload that is not a personal ID is sent to be read; the API says where each document stands.

export type IntakeStatus = NonNullable<VaultIntakeStatus>;

export const INTAKE_LABEL: Record<IntakeStatus, string> = {
  Waiting: 'Waiting to be read',
  NeedsReview: 'Read - needs review',
  Filed: 'Filed',
  Rejected: 'Rejected',
  CouldNotRead: "Couldn't read",
  Skipped: 'Skipped (personal ID)',
};

/** The pill class for an intake status: a read document wants a look, one that could not be read is a problem. */
export function intakePill(status: IntakeStatus): string {
  if (status === 'NeedsReview') return 'pill-warn';
  if (status === 'Filed') return 'pill-good';
  if (status === 'CouldNotRead') return 'pill-crit';
  return 'pill-idle';
}

/** Whether any document is still waiting for the intake worker, so the list should be looked at again shortly. */
export function anyWaiting(documents: readonly { intakeStatus: VaultIntakeStatus }[]): boolean {
  return documents.some((d) => d.intakeStatus === 'Waiting');
}

/** Whether the document can be sent to be read again: never a personal ID. */
export function canReadAgain(d: { isIdDocument: boolean }): boolean {
  return !d.isIdDocument;
}

// What the intake worker read (#48). Suggestions only: the owner reviews them in the review queue (#50), and nothing is filed
// or added to Levels before that.

/** The kinds the worker names, in plain words. */
export const INTAKE_KIND_LABEL: Record<string, string> = {
  Contract: 'Contract',
  W9: 'W-9',
  CertificateOfInsurance: 'Certificate of insurance',
  Invoice: 'Invoice',
  Receipt: 'Receipt',
  BankStatement: 'Bank statement',
  GovernmentId: 'Personal ID',
  Other: 'Other document',
};

export function intakeKindLabel(kind: string | null | undefined): string {
  return kind ? (INTAKE_KIND_LABEL[kind] ?? kind) : '';
}

/** The fields the worker reads, in plain words. An unknown name is shown as it is. */
export const INTAKE_FIELD_LABEL: Record<string, string> = {
  clientName: 'Client',
  title: 'Title',
  startDate: 'Starts',
  endDate: 'Ends',
  renewalTerms: 'Renewal',
  noticeTerms: 'Notice',
  noticeDate: 'Notice by',
  billingKind: 'Billing',
  amountCents: 'Amount',
  retainerEvery: 'Every',
  dueDay: 'Due day',
  hourlyRateCents: 'Hourly rate',
  invoiceCadence: 'Invoiced',
  name: 'Name',
  businessName: 'Business name',
  taxClassification: 'Tax classification',
  tinLastFour: 'Tax ID',
  signedDate: 'Signed',
  insurer: 'Insurer',
  insuredName: 'Insured',
  policyType: 'Policy type',
  effectiveDate: 'Effective',
  expiryDate: 'Expires',
  issuer: 'From',
  invoiceNumber: 'Invoice number',
  issueDate: 'Issued',
  dueDate: 'Due',
  merchant: 'Merchant',
  date: 'Date',
  totalCents: 'Total',
  currency: 'Currency',
  periodStart: 'Period from',
  periodEnd: 'Period to',
  closingBalanceCents: 'Ending balance',
  documentDate: 'Dated',
};

export function intakeFieldLabel(name: string): string {
  return INTAKE_FIELD_LABEL[name] ?? name;
}

const CHOICE_LABEL: Record<string, string> = {
  BiWeekly: 'Every two weeks',
  IndividualSoleProprietor: 'Individual / sole proprietor',
  CCorporation: 'C corporation',
  SCorporation: 'S corporation',
  TrustEstate: 'Trust / estate',
  LimitedLiabilityCompany: 'LLC',
};

/** A value as it is shown: amounts as money, dates as days, a tax ID as its last four digits only. */
export function formatIntakeValue(name: string, value: string): string {
  if (name.endsWith('Cents') && /^\d+$/.test(value)) return formatCents(Number(value));
  if ((name.endsWith('Date') || name === 'date' || name === 'periodStart' || name === 'periodEnd') && /^\d{4}-\d{2}-\d{2}$/.test(value)) {
    return formatDay(value);
  }
  if (name === 'tinLastFour') return `ending ${value}`;
  if (name === 'dueDay') return `day ${value}`;
  return CHOICE_LABEL[value] ?? value;
}

/**
 * Under what was read (#49): numbers such as an SSN, a tax ID, an ID number or an account, routing or card number are
 * masked before anything is stored, so only their last four digits show.
 */
export const INTAKE_MASKED_NOTE =
  'Long numbers such as SSNs, tax IDs, ID numbers and account, routing or card numbers keep only their last four digits (shown as ••••).';

/** How sure the worker was, as a whole percent. */
export function confidenceLabel(confidence: number): string {
  return `${Math.round(Math.min(1, Math.max(0, confidence)) * 100)}% sure`;
}

/** Whether there is anything read to show. */
/** The amount fields read, in the order a filed document's summary shows the first one there is. */
const FILED_AMOUNTS = ['totalCents', 'amountCents', 'closingBalanceCents', 'hourlyRateCents'];

/**
 * What a document filed from the review queue (#50) shows under its title (Phase 4 Done line, #54): the date on it and the
 * amount read, such as "Dated Jan 5, 2027 · Total $12.50". Empty for anything not filed, or filed with neither.
 */
export function filedSummary(d: { intakeStatus: VaultIntakeStatus; documentDate: string | null; intakeFields: readonly { name: string; value: string }[] }): string {
  if (d.intakeStatus !== 'Filed') return '';
  const parts: string[] = [];
  if (d.documentDate) parts.push(`Dated ${formatDay(d.documentDate)}`);
  for (const name of FILED_AMOUNTS) {
    const value = d.intakeFields.find((f) => f.name === name)?.value;
    if (value && /^\d+$/.test(value)) {
      parts.push(`${intakeFieldLabel(name)} ${formatIntakeValue(name, value)}`);
      break;
    }
  }
  return parts.join(' · ');
}

export function hasReading(d: { intakeStatus: VaultIntakeStatus; intakeKind: string | null; intakeFields: readonly unknown[] }): boolean {
  return d.intakeStatus === 'NeedsReview' && (d.intakeKind != null || d.intakeFields.length > 0);
}
