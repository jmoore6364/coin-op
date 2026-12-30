import { expect, test, type APIRequestContext } from '@playwright/test';

/**
 * Arcade mode is saved per user on the server (#35), so a test that turns it off would leave it off for the next one.
 * Files that care call this: every test starts and ends with arcade names on, the default.
 */
export function startInArcadeMode(): void {
  test.beforeEach(async ({ page }) => {
    await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
    await setArcadeMode(page.request, true);
  });
  test.afterEach(async ({ request }) => {
    await setArcadeMode(request, true);
  });
}

export async function setArcadeMode(request: APIRequestContext, on: boolean): Promise<void> {
  const response = await request.put('/api/me/preferences', { data: { arcadeMode: on } });
  expect(response.ok()).toBe(true);
}
