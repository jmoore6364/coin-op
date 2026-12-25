import { MileageRate } from '../../api/models/mileage-rate';
import { TransferKind } from '../../api/models/transfer-kind';
import { TransferResponse } from '../../api/models/transfer-response';

export const TRANSFER_KINDS: TransferKind[] = ['OwnerContribution', 'OwnerDistribution', 'Reimbursement', 'Mileage'];

export const TRANSFER_LABEL: Record<TransferKind, string> = {
  OwnerContribution: 'Owner contribution',
  OwnerDistribution: 'Owner distribution',
  Reimbursement: 'Reimbursement',
  Mileage: 'Mileage',
};

/** What each kind means, from the business's point of view. */
export const TRANSFER_HINT: Record<TransferKind, string> = {
  OwnerContribution: 'Personal puts money into the business.',
  OwnerDistribution: 'The business pays money out to Personal.',
  Reimbursement: 'The business owes Personal for a business cost Personal paid.',
  Mileage: 'The business owes Personal for business miles: miles times the rate per mile.',
};

/** The selected player's own side of a transfer: never the other entity's. */
export function sideCents(t: TransferResponse, playerKind: string): number {
  return playerKind === 'Personal' ? t.personalCents : t.businessCents;
}

/** The other entity in the transfer. */
export function otherEntityId(t: TransferResponse, playerKind: string): string {
  return playerKind === 'Personal' ? t.businessEntityId : t.personalEntityId;
}

/** What is still owed on this player's side: negative for a business (it owes), positive for Personal (it is owed). */
export function owedCents(transfers: readonly TransferResponse[], playerKind: string): number {
  return transfers.filter((t) => t.status === 'Owed').reduce((sum, t) => sum + sideCents(t, playerKind), 0);
}

/** Miles as typed, in tenths of a mile: "12.3" -> 123. Null unless positive with one decimal place at most. */
export function parseMilesTenths(text: string): number | null {
  const match = /^(\d+)(?:\.(\d))?$/.exec(text.trim());
  if (!match) return null;
  const tenths = Number(match[1]) * 10 + Number(match[2] ?? '0');
  return tenths > 0 && tenths <= 100_000 ? tenths : null;
}

/** Miles times cents per mile, to the cent, rounded half up as the API does. Whole numbers only: no floating point money. */
export function mileageCents(tenths: number, centsPerMile: number): number {
  return Math.floor((tenths * centsPerMile + 5) / 10);
}

/** The rate on a day: the latest starting on or before it. */
export function rateOn(rates: readonly MileageRate[], day: string): MileageRate | null {
  return [...rates].filter((r) => r.from <= day).sort((a, b) => b.from.localeCompare(a.from))[0] ?? null;
}

/** A rate as typed: whole cents per mile, 1 to 1000. */
export function parseRate(text: string): number | null {
  const trimmed = text.trim();
  if (!/^\d{1,4}$/.test(trimmed)) return null;
  const cents = Number(trimmed);
  return cents >= 1 && cents <= 1000 ? cents : null;
}
