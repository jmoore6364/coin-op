import { expect, test } from '@playwright/test';

// Phase 0's Done line: one command starts everything, the shell talks to the API, and the API
// talks to the extracted intake worker over RabbitMQ. Each later phase adds a spec for its own
// Done line next to this one.

test.beforeEach(async ({ page }) => {
  // Start every test in arcade mode, the default.
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('the shell loads with sample data and the API online', async ({ page }) => {
  await page.goto('/');

  await expect(page).toHaveURL(/\/home$/);
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('READY, OWNER');
  await expect(page.getByRole('alert')).toHaveCount(0); // no "API not reachable" banner

  // Every module reports in, with Ledger and Clients event-sourced.
  const modules = page.getByRole('table').getByRole('row');
  await expect(modules).toHaveCount(1 + 6);
  await expect(page.getByText('● event-sourced')).toHaveCount(2);
});

test('player select switches between the business and Personal', async ({ page }) => {
  await page.goto('/home');

  const player = page.getByRole('button', { name: 'Switch player (business or personal)' });
  await expect(player).toContainText('Acme LLC');

  await player.click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();

  await expect(player).toContainText('Personal');
  await expect(page.locator('main')).toContainText('· Personal');
});

test('arcade mode toggles between arcade and plain names', async ({ page }) => {
  await page.goto('/home');
  const nav = page.getByRole('navigation', { name: 'Main' });
  await expect(nav.getByRole('link', { name: /Coins/ })).toBeVisible();

  await page.getByLabel('Arcade mode').uncheck();

  await expect(nav.getByRole('link', { name: /Money/ })).toBeVisible();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('Welcome, Owner');
});

test('every area in the menu opens', async ({ page }) => {
  await page.goto('/home');
  const nav = page.getByRole('navigation', { name: 'Main' });

  for (const name of ['Levels', 'Worlds', 'Inventory', 'Coins', 'Tickets', 'Lives', 'Payroll']) {
    await nav.getByRole('link', { name: new RegExp(name) }).click();
    await expect(page.getByRole('heading', { level: 2 })).toHaveText(name.toUpperCase());
  }
});

test('a test file makes the round trip through the intake worker', async ({ page }) => {
  await page.goto('/home');
  const intake = page.getByRole('region', { name: 'Intake worker test' });
  const before = await intake.getByRole('listitem').count();

  await intake.getByRole('button', { name: 'INSERT COIN' }).click();

  // API -> RabbitMQ -> intake worker -> RabbitMQ -> API; the page polls for up to 10 seconds.
  await expect(intake.getByRole('listitem')).toHaveCount(before + 1, { timeout: 15_000 });
  await expect(intake.getByRole('alert')).toHaveCount(0);
});
