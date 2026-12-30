/** Levels (#31): helpers for the deadlines page. The API owns the dates; these only label them. */

import type { DeadlineKind } from '../../api/models/deadline-kind';
import type { DeadlineRecurrence } from '../../api/models/deadline-recurrence';
import type { DeadlineStatus } from '../../api/models/deadline-status';

export const KINDS: readonly DeadlineKind[] = ['Filing', 'Renewal', 'ClientRequirement', 'Task'];
export const RECURRENCES: readonly DeadlineRecurrence[] = ['None', 'Monthly', 'Quarterly', 'Yearly'];
export const STATUSES: readonly DeadlineStatus[] = ['Open', 'Done', 'Skipped'];

export const KIND_LABEL: Record<DeadlineKind, string> = {
  Filing: 'Filing',
  Renewal: 'Renewal',
  ClientRequirement: 'Client requirement',
  Task: 'Task',
};

export const RECURRENCE_LABEL: Record<DeadlineRecurrence, string> = {
  None: 'Once',
  Monthly: 'Monthly',
  Quarterly: 'Quarterly',
  Yearly: 'Yearly',
};

/** Within this many days an open deadline is called out. */
export const SOON_DAYS = 7;

/** "Due today", "3 days left", "1 day overdue". Empty when there is no count (closed deadlines). */
export function daysLeftLabel(days: number | null | undefined): string {
  if (days === null || days === undefined) return '';
  if (days === 0) return 'Due today';
  const n = Math.abs(days);
  const unit = n === 1 ? 'day' : 'days';
  return days > 0 ? `${n} ${unit} left` : `${n} ${unit} overdue`;
}

/** The pill for a days-left count: overdue is critical, due soon a warning. */
export function daysLeftPill(days: number | null | undefined): string {
  if (days === null || days === undefined) return 'pill-idle';
  if (days < 0) return 'pill-crit';
  if (days <= SOON_DAYS) return 'pill-warn';
  return 'pill-idle';
}

/** Open deadlines that are past due. */
export function overdueCount(list: readonly { daysLeft: number | null }[]): number {
  return list.filter((d) => d.daysLeft !== null && d.daysLeft < 0).length;
}
