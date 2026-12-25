import { expect, Page, test } from '@playwright/test';

// Coins (#12): categorize, recategorize, split and move transactions; the month's category totals follow.
// Made-up sample data only.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

const FEBRUARY = [
  'Date,Description,Amount',
  '2026-02-03,Sample Software Co,-120.00',
  '2026-02-10,Sample Diner,-45.10',
  '2026-02-14,Sample Grocer,-60.00',
].join('\n');

async function addCardWithStatement(page: Page, name: string, last4: string): Promise<void> {
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Bank or card issuer').fill('Sample Card');
  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles({ name: 'february.csv', mimeType: 'text/plain', buffer: Buffer.from(FEBRUARY, 'utf-8') });
  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await panel.getByRole('button', { name: 'IMPORT 3 ROWS' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 3 rows, skipped 0 already imported.');
  await panel.getByRole('button', { name: 'Close import' }).click();
}

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

function totalOf(page: Page, category: string) {
  return page
    .getByRole('table', { name: 'Category totals' })
    .getByRole('row')
    .filter({ has: page.getByRole('cell', { name: category, exact: true }) })
    .getByTestId('category-total');
}

test('categorize, split and move transactions with the month totals following', async ({ page }) => {
  const name = `E2E Card ${Date.now()}`;
  const last4 = randomLast4();
  await page.goto('/coins');
  await addCardWithStatement(page, name, last4);

  // Only this card, in February 2026.
  const list = page.getByRole('table', { name: 'Transactions' });
  await page.getByRole('combobox', { name: 'Account', exact: true }).selectOption({ label: `${name} •••• ${last4}` });
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: 'February 2026' });
  await expect(list.getByRole('row')).toHaveCount(4);
  await expect(totalOf(page, 'Uncategorized')).toHaveText('-$225.10');

  // Categorize, then recategorize.
  await list.getByLabel('Category for Sample Software Co').selectOption('Software');
  await expect(totalOf(page, 'Software')).toHaveText('-$120.00');
  await list.getByLabel('Category for Sample Diner').selectOption('Travel');
  await expect(totalOf(page, 'Travel')).toHaveText('-$45.10');
  await list.getByLabel('Category for Sample Diner').selectOption('Meals');
  await expect(totalOf(page, 'Meals')).toHaveText('-$45.10');
  await expect(totalOf(page, 'Travel')).toHaveCount(0);
  await expect(totalOf(page, 'Uncategorized')).toHaveText('-$60.00');

  // Split the software charge; the cents must add up.
  await list.getByRole('button', { name: 'Split Sample Software Co' }).click();
  const split = page.getByRole('group', { name: 'Split Sample Software Co' });
  await split.getByLabel('Amount 1').fill('80.01');
  await split.getByLabel('Category 2').selectOption('Office');
  await split.getByLabel('Amount 2').fill('30');
  await expect(split.getByTestId('split-remaining')).toHaveText('-$9.99');
  await expect(split.getByRole('button', { name: 'SAVE SPLIT' })).toBeDisabled();
  await split.getByRole('button', { name: 'Fill the rest' }).click();
  await expect(split.getByLabel('Amount 2')).toHaveValue('39.99');
  await expect(split.getByTestId('split-remaining')).toHaveText('$0.00');
  await split.getByRole('button', { name: 'SAVE SPLIT' }).click();
  await expect(split).toBeHidden();
  await expect(list.getByRole('row').filter({ hasText: 'Sample Software Co' }).getByTestId('split-summary')).toHaveText('Split: 2 categories');
  await expect(totalOf(page, 'Software')).toHaveText('-$80.01');
  await expect(totalOf(page, 'Office')).toHaveText('-$39.99');

  // Move the groceries to Personal: gone from the business, totals follow.
  await list.getByRole('button', { name: 'Move Sample Grocer' }).click();
  const move = page.getByRole('group', { name: 'Move Sample Grocer' });
  await move.getByLabel('Move to').selectOption({ label: 'Personal' });
  await move.getByRole('button', { name: 'Yes, move' }).click();
  await expect(list.getByRole('row').filter({ hasText: 'Sample Grocer' })).toHaveCount(0);
  await expect(totalOf(page, 'Uncategorized')).toHaveCount(0);

  // Under Personal it shows, with Personal's own categories.
  await switchPlayer(page, 'Personal');
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: 'February 2026' });
  const grocer = list.getByRole('row').filter({ hasText: 'Sample Grocer' });
  await expect(grocer).toContainText('from Acme LLC');
  await expect(list.getByRole('row').filter({ hasText: 'Sample Diner' })).toHaveCount(0);
  await expect(grocer.getByLabel('Category for Sample Grocer').locator('option', { hasText: 'Software' })).toHaveCount(0);
  await grocer.getByLabel('Category for Sample Grocer').selectOption('Groceries');
  await expect(totalOf(page, 'Groceries')).toHaveText('-$60.00');
  await expect(totalOf(page, 'Meals')).toHaveCount(0);

  // Clean up: back to the business and close the card.
  await switchPlayer(page, 'Acme LLC');
  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
});
