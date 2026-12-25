import { expect, Page, test } from '@playwright/test';

// Home screen (#16): coins in, coins out and net for the selected player's month, and lives at risk
// (drained, or renewing within 7 days). One player at a time, never a combined figure. Made-up sample data only.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

function isoDay(daysFromToday: number): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('home shows the selected player month: coins in, coins out and net', async ({ page }) => {
  // A month of its own, so the figures are exactly this statement's.
  const year = 2060 + Math.floor(Math.random() * 30);
  const name = `E2E Home Card ${Date.now()}`;
  const csv = ['Date,Description,Amount', `${year}-03-02,Sample Client payment,1200.00`, `${year}-03-05,Sample Software Co,-120.00`, `${year}-03-09,Sample Diner,-45.10`].join('\n');

  await page.goto('/coins');
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Bank or card issuer').fill('Sample Card');
  await form.getByLabel('Last 4 digits').fill(randomLast4());
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles({ name: 'march.csv', mimeType: 'text/plain', buffer: Buffer.from(csv, 'utf-8') });
  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await panel.getByRole('button', { name: 'IMPORT 3 ROWS' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 3 rows, skipped 0 already imported.');

  await page.goto('/home');
  const month = page.getByRole('region', { name: 'Coin count' });
  await month.getByRole('combobox', { name: 'Month' }).selectOption({ label: `March ${year}` });

  await expect(month.getByTestId('home-in')).toHaveText('$1,200.00');
  await expect(month.getByTestId('home-out')).toHaveText('-$165.10');
  await expect(month.getByTestId('home-net')).toHaveText('$1,034.90');
  await expect(month).toContainText('Acme LLC only.');

  // Plain labels.
  await page.getByLabel('Arcade mode').uncheck();
  const plain = page.getByRole('region', { name: 'This month' });
  await expect(plain).toContainText('Money in');
  await expect(plain).toContainText('Money out');
  await expect(plain).toContainText('Net');
  await page.getByLabel('Arcade mode').check();

  // Personal has its own month: Acme's statement is not in it.
  await switchPlayer(page, 'Personal');
  const personal = page.getByRole('region', { name: 'Coin count' });
  await expect(personal.getByRole('combobox', { name: 'Month' }).locator('option', { hasText: `March ${year}` })).toHaveCount(0);
});

test('home lists the selected player lives at risk: drained or renewing within a week', async ({ page }) => {
  const drained = `E2E Home Gym ${Date.now()}`;
  const renewing = `E2E Home Music ${Date.now()}`;
  const later = `E2E Home News ${Date.now()}`;

  await page.goto('/lives');
  await switchPlayer(page, 'Personal');
  for (const [vendor, nextBill, lastUsed] of [
    [drained, isoDay(20), isoDay(-90)],
    [renewing, isoDay(3), isoDay(0)],
    [later, isoDay(8), isoDay(0)],
  ]) {
    await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
    const form = page.getByRole('form', { name: 'Add a subscription' });
    await form.getByLabel('Vendor').fill(vendor);
    await form.getByLabel('Price (USD)').fill('12');
    await form.getByLabel('Next bill').fill(nextBill);
    await form.getByLabel('Last used').fill(lastUsed);
    await form.getByRole('button', { name: 'SAVE' }).click();
    await expect(form).toBeHidden();
  }

  await page.goto('/home');
  const risk = page.getByRole('region', { name: 'Lives at risk' });
  const list = risk.getByRole('list', { name: 'Lives at risk for Personal' });
  await expect(list.getByRole('listitem').filter({ hasText: drained })).toContainText('drained');
  await expect(list.getByRole('listitem').filter({ hasText: renewing })).toContainText('renews in 3 days');
  await expect(list.getByRole('listitem').filter({ hasText: later })).toHaveCount(0);
  expect(Number(await risk.getByTestId('home-drained-count').textContent())).toBeGreaterThanOrEqual(1);
  expect(Number(await risk.getByTestId('home-renewing-count').textContent())).toBeGreaterThanOrEqual(1);

  // Plain labels.
  await page.getByLabel('Arcade mode').uncheck();
  const plain = page.getByRole('region', { name: 'Subscriptions to review' });
  await expect(plain.getByRole('listitem').filter({ hasText: drained })).toContainText('unused 60+ days');

  // Acme LLC sees only its own lives.
  await page.getByLabel('Arcade mode').check();
  await switchPlayer(page, 'Acme LLC');
  await expect(page.getByRole('region', { name: 'Lives at risk' })).not.toContainText(drained);
  await expect(page.getByRole('region', { name: 'Lives at risk' })).not.toContainText(renewing);
});
