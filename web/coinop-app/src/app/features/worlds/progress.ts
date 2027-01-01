/**
 * Worlds (#41): helpers for the progress bars and the renewal calendar. The API works the figures out (per player, never
 * across players); these only turn them into widths and words.
 */

import type { CalendarEntryKind } from '../../api/models/calendar-entry-kind';
import type { CalendarEntryResponse } from '../../api/models/calendar-entry-response';
import { formatCents } from '../lives/money';

/** How much of the bar is filled: received out of expected, as a whole percent from 0 to 100. Nothing expected is 0. */
export function percent(received: number, expected: number | null | undefined): number {
  if (!expected || expected <= 0) return 0;
  return Math.max(0, Math.min(100, Math.round((received / expected) * 100)));
}

/** "$1,400.00 of $3,000.00 received", with "est." before an estimated figure, or "Nothing expected yet". */
export function receivedOfLabel(received: number, expected: number, estimate = false): string {
  if (expected <= 0 && received <= 0) return 'Nothing expected yet';
  return `${formatCents(received)} of ${estimate ? 'est. ' : ''}${formatCents(expected)} received`;
}

/** "2 overdue, $1,600.00 past due": what is still owed on the overdue payments; "" when none is overdue. */
export function overdueLabel(count: number, cents: number): string {
  if (count <= 0) return '';
  return `${count} overdue, ${formatCents(cents)} past due`;
}

/** "1 day overdue", "12 days overdue". */
export function daysOverdueLabel(days: number): string {
  return days === 1 ? '1 day overdue' : `${days} days overdue`;
}

export const CALENDAR_KIND_LABEL: Record<CalendarEntryKind, string> = {
  ContractEnds: 'Contract ends',
  MilestoneDue: 'Milestone due',
  ContractLapsed: 'Past its end date',
};
export const CALENDAR_KIND_PILL: Record<CalendarEntryKind, string> = { ContractEnds: 'pill-warn', MilestoneDue: 'pill-idle', ContractLapsed: 'pill-crit' };

/** "ended yesterday", "ended 12 days ago": an active contract past its end date (days left is negative). */
export function endedAgoWords(days: number): string {
  const n = Math.max(1, -days);
  return n === 1 ? 'ended yesterday' : `ended ${n} days ago`;
}

/** "today", "tomorrow", "in 21 days"; for a date already passed (a lapsed contract), "ended 3 days ago". */
export function daysLeftWords(days: number): string {
  if (days < 0) return endedAgoWords(days);
  if (days === 0) return 'today';
  return days === 1 ? 'tomorrow' : `in ${days} days`;
}

/** "Ends today", "ends tomorrow", "ends in 3 days": a contract's end, for Home. */
export function endsWords(days: number): string {
  if (days <= 0) return 'ends today';
  return days === 1 ? 'ends tomorrow' : `ends in ${days} days`;
}

export interface CalendarMonth {
  /** YYYY-MM. */
  key: string;
  /** "March 2027". */
  label: string;
  entries: CalendarEntryResponse[];
}

/** The key of the group of contracts past their end date, shown before the months. */
export const LAPSED_GROUP = 'lapsed';

/**
 * The entries by month, in date order (the API sends them by date); months with nothing are left out. Active contracts
 * already past their end date (lapsed) come first, in a group of their own.
 */
export function groupByMonth(entries: readonly CalendarEntryResponse[]): CalendarMonth[] {
  const sorted = [...entries].sort((a, b) => a.date.localeCompare(b.date));
  const lapsed = sorted.filter((e) => e.kind === 'ContractLapsed');
  const months: CalendarMonth[] = lapsed.length ? [{ key: LAPSED_GROUP, label: 'Past their end date', entries: lapsed }] : [];
  for (const e of sorted.filter((x) => x.kind !== 'ContractLapsed')) {
    const key = e.date.slice(0, 7);
    let month = months.find((m) => m.key === key);
    if (!month) {
      const [y, m] = key.split('-').map(Number);
      month = { key, label: new Date(y, m - 1, 1).toLocaleDateString('en-US', { month: 'long', year: 'numeric' }), entries: [] };
      months.push(month);
    }
    month.entries.push(e);
  }
  return months;
}
