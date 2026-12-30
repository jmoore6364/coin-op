import { expect, type Page, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';

// Arcade-mode toggle (#35): plain labels instead of arcade names, for an invited CPA. The choice is saved per user on the
// server, so it survives a reload and a new browser.

startInArcadeMode();

const title = (page: Page) => page.getByRole('heading', { level: 2 });
const nav = (page: Page) => page.getByRole('navigation', { name: 'Main' });

async function expectPlainLabels(page: Page) {
  await page.goto('/lives');
  await expect(title(page)).toHaveText('SUBSCRIPTIONS');
  await expect(page.getByRole('button', { name: '+ ADD' })).toBeVisible();
  await expect(page.getByRole('button', { name: '+ EXTRA LIFE' })).toHaveCount(0);

  await page.goto('/inventory');
  await expect(title(page)).toHaveText('DOCUMENTS');
  await expect(page.getByRole('region', { name: 'Pinned documents' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Upload a document' })).toBeVisible();

  await page.goto('/levels');
  await expect(title(page)).toHaveText('DEADLINES');
  await expect(page.getByTestId('boss-card')).toHaveAttribute('aria-label', 'Biggest deadline');
  await expect(page.getByText('On-time streak')).toBeVisible();

  await page.goto('/coins');
  await expect(title(page)).toHaveText('MONEY');

  // The menu: every area by its plain name, and the player select says Books.
  for (const name of ['Home', 'Deadlines', 'Clients', 'Documents', 'Money', 'Receipts', 'Subscriptions', 'Settings']) {
    await expect(nav(page).getByRole('link', { name: new RegExp(name) })).toBeVisible();
  }
  for (const name of ['Arcade', 'Levels', 'Worlds', 'Inventory', 'Coins', 'Tickets', 'Lives', 'Options']) {
    await expect(nav(page).getByRole('link', { name: new RegExp(`^\\W*${name}\\b`) })).toHaveCount(0);
  }
  await expect(page.getByRole('button', { name: 'Switch entity (business or personal)' })).toContainText('Books');
  await expect(page.getByRole('button', { name: /Switch player/ })).toHaveCount(0);
}

test('the arcade mode toggle switches to plain labels and the choice is kept', async ({ page, browser, baseURL }) => {
  await page.goto('/home');
  await expect(title(page)).toHaveText('READY, OWNER');
  await expect(nav(page).getByRole('link', { name: /Lives/ })).toBeVisible();

  const toggle = page.getByTestId('arcade-toggle');
  await expect(toggle).toBeChecked();
  const saved = page.waitForResponse((r) => r.url().endsWith('/api/me/preferences') && r.request().method() === 'PUT');
  await toggle.uncheck();
  expect((await saved).ok()).toBe(true);
  await expect(title(page)).toHaveText('Welcome, Owner');

  await expectPlainLabels(page);

  // A reload keeps plain names.
  await page.reload();
  await expect(title(page)).toHaveText('MONEY');
  await expect(page.getByTestId('arcade-toggle')).not.toBeChecked();

  // So does a new browser, with nothing in its local storage: the server has the choice.
  const fresh = await browser.newContext({ baseURL });
  try {
    const other = await fresh.newPage();
    await other.goto('/settings');
    await expect(title(other)).toHaveText('SETTINGS');
    await expect(other.getByTestId('settings-arcade-toggle')).not.toBeChecked();
    await expect(other.getByTestId('arcade-mode-status')).toHaveText('Plain names are on.');

    // Back on from Settings.
    await other.getByTestId('settings-arcade-toggle').check();
    await expect(title(other)).toHaveText('OPTIONS');
    await expect(other.getByTestId('arcade-mode-status')).toHaveText('Arcade names are on.');
    await expect(other.getByTestId('arcade-toggle')).toBeChecked();
    await expect(nav(other).getByRole('link', { name: /Inventory/ })).toBeVisible();
  } finally {
    await fresh.close();
  }

  await page.reload();
  await expect(title(page)).toHaveText('COINS');
});
