/** Worlds (#42): helpers for a client's requirements. The API owns the dates and the status; these only label them. */

import type { RequirementRecurrence } from '../../api/models/requirement-recurrence';
import type { RequirementStatus } from '../../api/models/requirement-status';
import type { RequirementType } from '../../api/models/requirement-type';
import { NAV } from '../../core/nav';

export const REQUIREMENT_TYPES: readonly RequirementType[] = ['CertificateOfInsurance', 'BankProof', 'WorkersCompForm', 'W9', 'Other'];
export const REQUIREMENT_RECURRENCES: readonly RequirementRecurrence[] = ['Yearly', 'Quarterly', 'Monthly', 'None'];

export const REQUIREMENT_TYPE_LABEL: Record<RequirementType, string> = {
  CertificateOfInsurance: 'Certificate of insurance',
  BankProof: 'Bank proof',
  WorkersCompForm: "Workers' comp form",
  W9: 'W-9',
  Other: 'Other',
};

export const REQUIREMENT_RECURRENCE_LABEL: Record<RequirementRecurrence, string> = {
  None: 'Once',
  Monthly: 'Monthly',
  Quarterly: 'Quarterly',
  Yearly: 'Yearly',
};

export const REQUIREMENT_STATUS_LABEL: Record<RequirementStatus, string> = {
  Current: 'Current',
  DueSoon: 'Due soon',
  Overdue: 'Overdue',
};

export const REQUIREMENT_STATUS_PILL: Record<RequirementStatus, string> = {
  Current: 'pill-idle',
  DueSoon: 'pill-warn',
  Overdue: 'pill-crit',
};

/** "Due today", "12 days left", "3 days overdue". */
export function renewByLabel(days: number): string {
  if (days === 0) return 'Due today';
  const n = Math.abs(days);
  const unit = n === 1 ? 'day' : 'days';
  return days > 0 ? `${n} ${unit} left` : `${n} ${unit} overdue`;
}

function area(path: string, arcade: boolean): string {
  const item = NAV.find((n) => n.path === path)!;
  return arcade ? item.arcade : item.plain;
}

/** "On Levels" (or "On Deadlines" in plain mode): its date was sent as a deadline. */
export function onLevelsLabel(arcade: boolean): string {
  return `On ${area('levels', arcade)}`;
}

/** The linked document's title, or a note when it is no longer in Inventory (deleted, or another player's). */
export function documentLabel(id: string | null | undefined, titles: ReadonlyMap<string, string>, arcade: boolean): string {
  if (!id) return '';
  return titles.get(id) ?? `Linked document (not in ${area('inventory', arcade)})`;
}

/**
 * The next renew-by date one period on, as the API works it out: on the requirement's anchor day (the day of the month it
 * falls on, kept through shorter months: anchored on the 31st, Feb 28 is followed by Mar 31), or the last day of a shorter
 * month. Without an anchor day, the current date's day. Null for a one-off.
 */
export function nextRenewBy(day: string, recurrence: RequirementRecurrence, anchorDay?: number | null): string | null {
  const months = recurrence === 'Monthly' ? 1 : recurrence === 'Quarterly' ? 3 : recurrence === 'Yearly' ? 12 : 0;
  if (!months) return null;
  const [y, m, d] = day.split('-').map(Number);
  const first = new Date(y, m - 1 + months, 1);
  const last = new Date(first.getFullYear(), first.getMonth() + 1, 0).getDate();
  const pad = (n: number) => String(n).padStart(2, '0');
  const anchor = anchorDay && anchorDay >= 1 && anchorDay <= 31 ? anchorDay : d;
  return `${first.getFullYear()}-${pad(first.getMonth() + 1)}-${pad(Math.min(anchor, last))}`;
}
