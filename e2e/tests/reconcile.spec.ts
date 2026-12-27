import { expect, Page, test } from '@playwright/test';

// Coins (#14): reconcile a month against the statement, close it, see a closed month refuse changes, reopen it.
// Made-up sample data only.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

// -120.00 - 45.10 - 60.00 = -225.10
const FEBRUARY = [
  'Date,Description,Amount',
  '2026-02-03,Sample Software Co,-120.00',
  '2026-02-10,Sample Diner,-45.10',
  '2026-02-14,Sample Grocer,-60.00',
].join('\n');

async function addAccountWithStatement(page: Page, name: string, last4: string): Promise<void> {
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Checking' });
  await form.getByLabel('Bank or card issuer').fill('Sample Bank');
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

test('reconcile and close a month, then reopen it to change it', async ({ page }) => {
  const name = `E2E Bank ${Date.now()}`;
  const last4 = randomLast4();
  await page.goto('/coins');
  await addAccountWithStatement(page, name, last4);

  await page.getByRole('button', { name: `Reconcile months of ${name}` }).click();
  const months = page.getByRole('region', { name: `Months of ${name}` });
  const february = months.getByRole('row').filter({ hasText: 'February 2026' }).first();
  await expect(february.getByTestId('period-activity')).toHaveText('-$225.10');
  await expect(february.getByTestId('period-closing')).toHaveText('—');
  await expect(february.getByTestId('period-status')).toHaveText(/Not reconciled|INSERT COIN/);

  // The first month needs its opening balance. A wrong ending balance shows the difference.
  await february.getByRole('button', { name: 'Enter the statement balance for February 2026' }).click();
  const balance = months.getByRole('group', { name: 'Statement balance for February 2026' });
  await balance.getByLabel('Opening balance').fill('1,000.00');
  await balance.getByLabel('Statement ending balance').fill('770');
  await balance.getByRole('button', { name: 'SAVE BALANCE' }).click();
  await expect(balance).toBeHidden();
  await expect(february.getByTestId('period-opening')).toHaveText('$1,000.00');
  await expect(february.getByTestId('period-closing')).toHaveText('$774.90');
  await expect(february.getByTestId('period-difference')).toHaveText('-$4.90');
  await expect(february.getByTestId('period-status')).toHaveText(/Out of balance|TILT/);
  await expect(february.getByRole('button', { name: 'Reconcile February 2026' })).toHaveCount(0);

  // The right ending balance: the difference is zero and the month can be reconciled, then closed.
  await february.getByRole('button', { name: 'Enter the statement balance for February 2026' }).click();
  await balance.getByLabel('Statement ending balance').fill('774.90');
  await balance.getByRole('button', { name: 'SAVE BALANCE' }).click();
  await expect(february.getByTestId('period-difference')).toHaveText('$0.00');
  await february.getByRole('button', { name: 'Reconcile February 2026' }).click();
  await expect(february.getByTestId('period-status')).toHaveText(/Reconciled|MATCHED/);
  await february.getByRole('button', { name: 'Close February 2026' }).click();
  await february.getByRole('button', { name: 'Yes, close' }).click();
  await expect(february.getByTestId('period-status')).toHaveText(/Closed|GAME OVER/);

  // A closed month refuses categorizing.
  const list = page.getByRole('table', { name: 'Transactions' });
  await page.getByRole('combobox', { name: 'Account', exact: true }).selectOption({ label: `${name} •••• ${last4}` });
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: 'February 2026' });
  await expect(list.getByRole('row')).toHaveCount(4);
  // Other accounts have a Sample Diner too: make sure the rows on screen are this account's.
  await expect(list.getByRole('row').filter({ hasText: 'Sample Diner' })).toContainText(name);
  await list.getByLabel('Category for Sample Diner').selectOption('Meals');
  await expect(page.locator('section[aria-labelledby="tx-h"]').getByRole('alert'))
    .toContainText('February 2026 is closed for this account');
  await expect(list.getByLabel('Category for Sample Diner')).toHaveValue('');

  // Reopen with a reason: still reconciled, and categorizing works again.
  await february.getByRole('button', { name: 'Reopen February 2026' }).click();
  const reopen = months.getByRole('group', { name: 'Reopen February 2026' });
  await reopen.getByLabel('Why reopen it?').fill('Categorize the diner');
  await reopen.getByRole('button', { name: 'Yes, reopen' }).click();
  await expect(february.getByTestId('period-status')).toHaveText(/Reconciled|MATCHED/);
  await expect(months).toContainText('Reopened: Categorize the diner');
  await list.getByLabel('Category for Sample Diner').selectOption('Meals');
  await expect(list.getByLabel('Category for Sample Diner')).toHaveValue('Meals');

  // Clean up: close the account.
  await months.getByRole('button', { name: 'Close months' }).click();
  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
});
