import { test } from '@playwright/test';

/**
 * Dates for the tests, as the app sees them. The app runs on this computer and counts days by its local clock
 * (TimeProvider.GetLocalNow), so the tests use the same local calendar: never UTC, whose date differs in the evening.
 */

/** A local date, days from today, as the date inputs want it (YYYY-MM-DD). */
export function isoDay(daysFromToday = 0): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

/** How close to local midnight a test may start: longer than any one test takes. */
const MIDNIGHT_MARGIN_MS = 90_000;

/**
 * For files whose tests compare dates with the app ("2 days left", "expires in 5 days", this month's charges): a test that
 * would start just before local midnight waits until just after it, so the day cannot change between working out a date
 * here and the app checking it.
 */
export function clearOfMidnight(): void {
  test.beforeEach(async () => {
    const now = new Date();
    const nextDay = new Date(now);
    nextDay.setHours(24, 0, 2, 0);
    const wait = nextDay.getTime() - now.getTime();
    if (wait > MIDNIGHT_MARGIN_MS) return;
    test.setTimeout(test.info().timeout + wait);
    await new Promise((resolve) => setTimeout(resolve, wait));
  });
}
