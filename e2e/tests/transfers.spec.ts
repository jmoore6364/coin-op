import { expect, Page, test } from '@playwright/test';

// Coins (#13): typed transfers between Acme LLC and Personal. A business charge on a personal card becomes a
// reimbursement owed by the business; mileage is miles times the rate; each side's totals show only its own half.
// Made-up sample data only.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

const AUGUST = ['Date,Description,Amount', '2032-08-04,Sample Office Supply,-89.99', '2032-08-06,Sample Grocer,-40.00'].join('\n');

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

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
  await panel.getByLabel('Statement file').setInputFiles({ name: 'august.csv', mimeType: 'text/plain', buffer: Buffer.from(AUGUST, 'utf-8') });
  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await panel.getByRole('button', { name: 'IMPORT 2 ROWS' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 2 rows, skipped 0 already imported.');
  await panel.getByRole('button', { name: 'Close import' }).click();
}

function totalOf(page: Page, category: string) {
  return page
    .getByRole('table', { name: 'Category totals' })
    .getByRole('row')
    .filter({ has: page.getByRole('cell', { name: category, exact: true }) })
    .getByTestId('category-total');
}

function transferRow(page: Page, text: string) {
  return page.getByRole('table', { name: 'Transfers' }).getByRole('row').filter({ hasText: text });
}

async function cents(page: Page, testId: string): Promise<number> {
  const text = (await page.getByTestId(testId).textContent()) ?? '';
  return Math.round(Number(text.replace(/[$,]/g, '')) * 100);
}

function dollars(c: number): string {
  return `$${(c / 100).toFixed(2)}`;
}

async function pickMonth(page: Page, label: string): Promise<void> {
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label });
}

test('business charge, mileage and owner contribution post to both sides, each showing its own half', async ({ page }) => {
  const name = `E2E Personal Card ${Date.now()}`;
  const last4 = randomLast4();
  await page.goto('/coins');
  await switchPlayer(page, 'Personal');
  await addCardWithStatement(page, name, last4);
  await pickMonth(page, 'August 2032');

  const list = page.getByRole('table', { name: 'Transactions' });
  await expect(page.getByRole('table', { name: 'Transfers' })).not.toContainText('Loading');
  const owedBefore = await cents(page, 'owed-total');

  // A business cost paid on the personal card: the business owes it back.
  await list.getByRole('button', { name: 'Business charge Sample Office Supply' }).click();
  const charge = page.getByRole('group', { name: 'Business charge Sample Office Supply' });
  await charge.getByLabel('Business that owes it').selectOption({ label: 'Acme LLC' });
  await charge.getByRole('button', { name: 'Yes, business charge' }).click();
  await expect(charge).toBeHidden();
  const officeRow = list.getByRole('row').filter({ hasText: 'Sample Office Supply' });
  await expect(officeRow.getByTestId('reimbursement-pill')).toHaveText('business owes it');
  await expect(officeRow.getByRole('button', { name: 'Business charge Sample Office Supply' })).toHaveCount(0);
  await expect(totalOf(page, 'Reimbursement')).toHaveText('$89.99');
  await expect(transferRow(page, 'Sample Office Supply').getByTestId('transfer-side')).toHaveText('$89.99');
  await expect(transferRow(page, 'Sample Office Supply').getByTestId('transfer-status')).toHaveText('owed');
  await expect(page.getByTestId('owed-total')).toHaveText(dollars(owedBefore + 8999));

  // A mileage rate for the month, then a trip: 10 miles at 80 cents.
  await page.getByRole('button', { name: 'Mileage rates' }).click();
  const rates = page.getByRole('group', { name: 'Mileage rates' });
  await expect(rates).toContainText('Confirm the current IRS standard mileage rate');
  const fromFields = rates.getByLabel(/^From \d+$/);
  await expect(fromFields.first()).toBeVisible();
  const before = await fromFields.count();
  await rates.getByRole('button', { name: 'Add rate' }).click();
  await expect(fromFields).toHaveCount(before + 1);
  await fromFields.last().fill('2032-08-01');
  await rates.getByLabel(/^Cents per mile \d+$/).last().fill('80');
  await rates.getByRole('button', { name: 'SAVE RATES' }).click();
  await expect(rates).toBeHidden();

  await page.getByRole('button', { name: /\+ (SWAP|TRANSFER)/ }).click();
  const form = page.getByRole('form', { name: 'Record a transfer' });
  await form.getByLabel('Type').selectOption({ label: 'Mileage' });
  await form.getByLabel('Business').selectOption({ label: 'Acme LLC' });
  await form.getByLabel('Day').fill('2032-08-10');
  await form.getByLabel('Miles').fill('10');
  await expect(form.getByTestId('mileage-amount')).toHaveText('$8.00');
  await expect(form).toContainText('Confirm the current IRS standard mileage rate');
  await form.getByLabel('Note').fill('Sample client visit');
  await form.getByRole('button', { name: 'RECORD' }).click();
  await expect(form).toBeHidden();
  await expect(transferRow(page, 'Sample client visit').getByTestId('transfer-side')).toHaveText('$8.00');
  await expect(transferRow(page, 'Sample client visit')).toContainText('10 mi at 80¢');
  await expect(totalOf(page, 'Mileage')).toHaveText('$8.00');

  // The business pays the office supplies back.
  await transferRow(page, 'Sample Office Supply').getByRole('button', { name: 'Mark paid Sample Office Supply' }).click();
  await transferRow(page, 'Sample Office Supply').getByRole('button', { name: 'Yes, paid' }).click();
  await expect(transferRow(page, 'Sample Office Supply').getByTestId('transfer-status')).toContainText('paid');
  await expect(officeRow.getByTestId('reimbursement-pill')).toHaveText('reimbursed');
  await expect(page.getByTestId('owed-total')).toHaveText(dollars(owedBefore + 800));

  // The business sees its own side only: the cost, and what it owes.
  await switchPlayer(page, 'Acme LLC');
  await pickMonth(page, 'August 2032');
  await expect(transferRow(page, 'Sample Office Supply').getByTestId('transfer-side')).toHaveText('-$89.99');
  await expect(transferRow(page, 'Sample client visit').getByTestId('transfer-side')).toHaveText('-$8.00');
  await expect(totalOf(page, 'Reimbursement')).toHaveText('-$89.99');
  await expect(totalOf(page, 'Mileage')).toHaveText('-$8.00');
  await expect(list.getByRole('row').filter({ hasText: 'Sample Office Supply' })).toHaveCount(0);

  // An owner contribution from the business side.
  await page.getByRole('button', { name: /\+ (SWAP|TRANSFER)/ }).click();
  await form.getByLabel('Type').selectOption({ label: 'Owner contribution' });
  await form.getByLabel('Personal side').selectOption({ label: 'Personal' });
  await form.getByLabel('Day').fill('2032-08-15');
  await form.getByLabel('Amount').fill('500');
  await form.getByLabel('Note').fill('Sample startup money');
  await form.getByRole('button', { name: 'RECORD' }).click();
  await expect(form).toBeHidden();
  await expect(transferRow(page, 'Sample startup money').getByTestId('transfer-side')).toHaveText('$500.00');
  await expect(transferRow(page, 'Sample startup money').getByTestId('transfer-status')).toHaveText('posted');
  await expect(totalOf(page, 'Owner contribution')).toHaveText('$500.00');

  // Personal's half is the other way round.
  await switchPlayer(page, 'Personal');
  await pickMonth(page, 'August 2032');
  await expect(transferRow(page, 'Sample startup money').getByTestId('transfer-side')).toHaveText('-$500.00');
  await expect(totalOf(page, 'Owner contribution')).toHaveText('-$500.00');

  // Clean up: take the 2032 rate out again (the latest, so the last one) and close the card.
  await page.getByRole('button', { name: 'Mileage rates' }).click();
  await expect(fromFields).toHaveCount(before + 1);
  await expect(fromFields.last()).toHaveValue('2032-08-01');
  await rates.getByRole('button', { name: /^Remove rate \d+$/ }).last().click();
  await expect(fromFields).toHaveCount(before);
  await rates.getByRole('button', { name: 'SAVE RATES' }).click();
  await expect(rates).toBeHidden();
  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
});
