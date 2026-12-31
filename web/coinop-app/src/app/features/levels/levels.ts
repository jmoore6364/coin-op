/** Levels (#31): helpers for the deadlines page. The API owns the dates; these only label them. */

import { pickLabel, TERMS } from '../../core/labels';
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

/** Levels (#32): the reminder window an open deadline is in, 14 or 3 days out. */
export function reminderLabel(window: number | null | undefined): string {
  if (window === 14) return '14-day reminder';
  if (window === 3) return '3-day reminder';
  return '';
}

/** The 14-day reminder is quiet, the 3-day one critical. */
export function reminderPill(window: number | null | undefined): string {
  return window === 3 ? 'pill-crit' : 'pill-idle';
}

export interface Countdown {
  /** False once the due day is over. */
  running: boolean;
  days: number;
  hours: number;
  /** "40 days", "1 day 5 hours", "3 hours", "under 1 hour", "Overdue". */
  label: string;
}

const HOUR = 60 * 60 * 1000;

/**
 * Time left to the end of the due day (local midnight after it), as of `now`. Whole days, and hours too when under
 * 2 days are left.
 */
export function countdown(dueDate: string, now: Date): Countdown {
  const [y, m, d] = dueDate.split('-').map(Number);
  const end = new Date(y, m - 1, d + 1);
  const ms = end.getTime() - now.getTime();
  if (ms <= 0) return { running: false, days: 0, hours: 0, label: 'Overdue' };
  const totalHours = Math.floor(ms / HOUR);
  const days = Math.floor(totalHours / 24);
  const hours = totalHours % 24;
  const plural = (n: number, unit: string) => `${n} ${unit}${n === 1 ? '' : 's'}`;
  if (ms >= 48 * HOUR) return { running: true, days, hours, label: plural(days, 'day') };
  if (totalHours === 0) return { running: true, days, hours, label: 'under 1 hour' };
  const label = days > 0 ? `${plural(days, 'day')} ${plural(hours, 'hour')}` : plural(hours, 'hour');
  return { running: true, days, hours, label };
}

/** Levels (#33, #42): the modules that make deadlines from their events, by the name the API gives them, with both labels. */
const SOURCES: Record<string, { arcade: string; plain: string }> = {
  Documents: { arcade: 'Inventory', plain: 'Documents' },
  Subscriptions: { arcade: 'Lives', plain: 'Subscriptions' },
  Clients: { arcade: 'Worlds', plain: 'Clients' },
};

/** "from Inventory" (or "from Documents" in plain mode) for a deadline another module made; empty for one added by hand. */
export function sourceLabel(module: string | null | undefined, arcade: boolean): string {
  if (!module) return '';
  const names = SOURCES[module];
  return `from ${names ? (arcade ? names.arcade : names.plain) : module}`;
}

/**
 * Where "check now" looks, by the areas' names in the current mode: "Inventory, Lives and Worlds" or "Documents,
 * Subscriptions and Clients".
 */
export function sourcesLabel(arcade: boolean): string {
  const names = (module: string) => (arcade ? SOURCES[module].arcade : SOURCES[module].plain);
  return `${names('Documents')}, ${names('Subscriptions')} and ${names('Clients')}`;
}

/** What a "check now" found, e.g. "Added 2 levels from Inventory, Lives and Worlds, and 1 for another player." */
export function sourceCheckNotice(added: number, forOthers: number, arcade: boolean): string {
  const unit = arcade ? 'level' : 'deadline';
  const plural = (n: number) => `${n} ${unit}${n === 1 ? '' : 's'}`;
  const others = forOthers > 0 ? `${forOthers} for ${pickLabel(forOthers === 1 ? TERMS.anotherPlayer : TERMS.otherPlayers, arcade)}` : '';
  if (added === 0 && !others) return `Nothing new from ${sourcesLabel(arcade)}.`;
  if (added === 0) return `Nothing new for this ${pickLabel(TERMS.player, arcade)} from ${sourcesLabel(arcade)}; added ${others}.`;
  return `Added ${plural(added)} from ${sourcesLabel(arcade)}${others ? `, and ${others}` : ''}.`;
}
