/** Inventory (#25): helpers for the document vault page. The API checks every file by its content; these only save a wasted upload. */

import type { VaultAuditAction } from '../../api/models/vault-audit-action';
import type { VaultDocumentType } from '../../api/models/vault-document-type';
import type { VaultShareLinkState } from '../../api/models/vault-share-link-state';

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
  Other: 'Other',
};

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

export type ExpiryState = 'none' | 'expired' | 'soon' | 'ok';

/** Days before the expiry date when a document is shown as running out. */
export const SOON_DAYS = 30;

/** Whether the document has run out, runs out within SOON_DAYS, or is fine. Days are ISO dates (YYYY-MM-DD). */
export function expiryState(expiresOn: string | null | undefined, today: string): ExpiryState {
  if (!expiresOn) return 'none';
  if (expiresOn < today) return 'expired';
  return daysBetween(today, expiresOn) <= SOON_DAYS ? 'soon' : 'ok';
}

function daysBetween(from: string, to: string): number {
  const utc = (day: string) => {
    const [y, m, d] = day.split('-').map(Number);
    return Date.UTC(y, m - 1, d);
  };
  return Math.round((utc(to) - utc(from)) / 86_400_000);
}

/** The pill class for an expiry: run out is critical, running out is a warning. */
export function expiryPill(state: ExpiryState): string {
  if (state === 'expired') return 'pill-crit';
  if (state === 'soon') return 'pill-warn';
  return 'pill-idle';
}

export const EXPIRY_LABEL: Record<ExpiryState, string> = {
  none: 'no expiry',
  expired: 'expired',
  soon: 'expires soon',
  ok: 'current',
};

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
  Deleted: 'Deleted',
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
