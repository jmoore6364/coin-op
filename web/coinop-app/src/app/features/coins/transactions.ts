import { CategoryLine } from '../../api/models/category-line';
import { centsToInput, parseDollars } from '../lives/money';

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];

/** "2026-03" -> "March 2026". */
export function monthLabel(period: string): string {
  const [y, m] = period.split('-').map(Number);
  return MONTHS[m - 1] ? `${MONTHS[m - 1]} ${y}` : period;
}

export function categoryLabel(category: string | null | undefined): string {
  return category ? category : 'Uncategorized';
}

/** What the row's category picker shows: the one category, "" when uncategorized, null when split. */
export function singleCategory(lines: readonly CategoryLine[]): string | null {
  if (lines.length === 0) return '';
  return lines.length === 1 ? lines[0].category : null;
}

/** A split line as typed: a category and a dollar amount without a sign. */
export interface SplitDraft {
  category: string;
  amount: string;
}

/**
 * Turns typed split lines into cents with the transaction's sign. Amounts are entered as positive dollars;
 * a charge's lines come out negative. Null when an amount isn't a valid amount.
 */
export function splitLines(totalCents: number, drafts: readonly SplitDraft[]): CategoryLine[] | null {
  const sign = totalCents < 0 ? -1 : 1;
  const lines: CategoryLine[] = [];
  for (const d of drafts) {
    const cents = parseDollars(d.amount);
    if (cents === null) return null;
    lines.push({ category: d.category, amountCents: sign * cents });
  }
  return lines;
}

/** Cents still to assign: the total less what the lines take. Zero when the split adds up. */
export function splitRemaining(totalCents: number, drafts: readonly SplitDraft[]): number | null {
  const lines = splitLines(totalCents, drafts);
  return lines === null ? null : totalCents - lines.reduce((sum, l) => sum + l.amountCents, 0);
}

/**
 * Sets the last line to whatever the other lines leave of the total. Leaves the lines alone when the others
 * don't parse or already take the whole amount.
 */
export function fillLast(totalCents: number, drafts: readonly SplitDraft[]): SplitDraft[] {
  if (drafts.length === 0) return [...drafts];
  const others = splitLines(totalCents, drafts.slice(0, -1));
  if (others === null) return [...drafts];
  const left = totalCents - others.reduce((sum, l) => sum + l.amountCents, 0);
  if (left === 0 || Math.sign(left) !== Math.sign(totalCents)) return [...drafts];
  return [...drafts.slice(0, -1), { ...drafts[drafts.length - 1], amount: centsToInput(Math.abs(left)) }];
}

/** Why a split can't be saved yet, or null when it can. */
export function splitProblem(totalCents: number, drafts: readonly SplitDraft[]): string | null {
  if (drafts.length < 2) return 'A split needs at least two lines.';
  if (drafts.some((d) => !d.category)) return 'Pick a category for every line.';
  if (new Set(drafts.map((d) => d.category.toLowerCase())).size !== drafts.length) return 'Use each category on one line only.';
  const remaining = splitRemaining(totalCents, drafts);
  if (remaining === null) return 'Enter each amount in dollars, like 12.50.';
  const lines = splitLines(totalCents, drafts)!;
  if (lines.some((l) => l.amountCents === 0)) return 'Every line needs an amount.';
  return remaining === 0 ? null : 'The lines must add up to the transaction exactly.';
}

/** One category per line, blanks dropped. */
export function parseCategories(text: string): string[] {
  return text
    .split(/\r?\n/)
    .map((s) => s.trim())
    .filter((s) => s.length > 0);
}
