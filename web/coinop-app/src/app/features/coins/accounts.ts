import { AccountKind } from '../../api/models/account-kind';

export const KINDS: readonly AccountKind[] = ['Checking', 'Savings', 'CreditCard'];
export const KIND_LABEL: Record<AccountKind, string> = { Checking: 'Checking', Savings: 'Savings', CreditCard: 'Credit card' };

/**
 * The last four digits of an account number, or null. Anything longer is refused rather than cut down,
 * so a full number pasted by mistake is never sent to the API.
 */
export function parseLast4(text: string): string | null {
  const trimmed = text.trim();
  return /^\d{4}$/.test(trimmed) ? trimmed : null;
}

export function masked(last4: string): string {
  return `•••• ${last4}`;
}
