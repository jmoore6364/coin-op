import { expect, type Page, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { overflows } from './tables';

// The pages' tables fit a normal 1280-pixel window (Playwright's Desktop Chrome): no sideways scrollbar, and no row button
// cut off at the right edge. Buttons that don't fit on one line wrap onto a second one. Runs late, so the earlier tests
// have left rows in every table.

startInArcadeMode();

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

test('every table fits the page at 1280 pixels, for both players', async ({ page }) => {
  expect(page.viewportSize()?.width).toBe(1280);
  for (const player of ['Acme LLC', 'Personal']) {
    await page.goto('/home');
    await switchPlayer(page, player);
    for (const path of ['/inventory', '/levels', '/worlds', '/coins', '/receipts', '/lives']) {
      await page.goto(path);
      await expect(page.locator('main table').first()).toBeVisible();
      await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
      expect(await overflows(page), `${path} for ${player}`).toEqual([]);
    }
    // Lives with every player shown has one more column.
    await page.goto('/lives');
    await page.getByRole('button', { name: /ALL PLAYERS/ }).click();
    await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
    expect(await overflows(page), `/lives, all players`).toEqual([]);
  }
});
