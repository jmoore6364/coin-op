import { AccountPeriodResponse } from '../../api/models/account-period-response';
import { PeriodStatus } from '../../api/models/period-status';
import { centsToInput, parseDollars } from '../lives/money';

/** Plain and arcade labels for where a month stands against its statement. */
export const STATUS_LABEL: Record<PeriodStatus, { plain: string; arcade: string }> = {
  Open: { plain: 'Not reconciled', arcade: 'INSERT COIN' },
  OutOfBalance: { plain: 'Out of balance', arcade: 'TILT' },
  Reconciled: { plain: 'Reconciled', arcade: 'MATCHED' },
  Closed: { plain: 'Closed', arcade: 'GAME OVER' },
};

export const STATUS_PILL: Record<PeriodStatus, string> = {
  Open: 'pill-idle',
  OutOfBalance: 'pill-crit',
  Reconciled: 'pill-good',
  Closed: 'pill-idle',
};

/**
 * A balance as typed, into cents: "1,234.56", "-25", "$-3.10" or "-$3.10". Balances can be negative (a card that is owed).
 * Null when it isn't an amount.
 */
export function parseBalance(text: string): number | null {
  const t = text.trim().replace(/^\$\s*-/, '-');
  const negative = t.startsWith('-');
  const cents = parseDollars(negative ? t.slice(1) : t);
  if (cents === null) return null;
  return negative && cents !== 0 ? -cents : cents;
}

/** Cents as an editable balance, sign kept: -1999 -> "-19.99". */
export function balanceToInput(cents: number | null | undefined): string {
  if (cents === null || cents === undefined) return '';
  return (cents < 0 ? '-' : '') + centsToInput(Math.abs(cents));
}

/** The month can be marked reconciled: a statement balance entered, it adds up, and it isn't marked yet. */
export function canReconcile(p: AccountPeriodResponse): boolean {
  return p.status === 'OutOfBalance' && p.differenceCents === 0;
}

/** The month needs its opening balance typed in: there is none entered and none to carry from an earlier month. */
export function needsOpening(p: AccountPeriodResponse): boolean {
  return p.openingCents === null;
}
