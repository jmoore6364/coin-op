/** Home screen helpers (#16). Figures are one player's: there is never a combined figure across players. */

/** This month as yyyy-MM, in local time. */
export function thisMonth(now: Date = new Date()): string {
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}`;
}

/** The months to pick from: this month and every month with activity, newest first, each once. */
export function monthOptions(current: string, months: readonly string[]): string[] {
  return [...new Set([current, ...months])].sort().reverse();
}

/** When a life renews, in words: "today", "tomorrow", "in 3 days". */
export function renewsLabel(days: number): string {
  if (days <= 0) return 'today';
  return days === 1 ? 'tomorrow' : `in ${days} days`;
}
