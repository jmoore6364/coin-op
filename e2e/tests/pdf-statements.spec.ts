import { expect, Page, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight } from './days';

// PDF-only statements (#21). In the e2e AppHost the intake worker uses its sample statement reader (made-up rows,
// never the Claude API): any PDF reads as three rows last month (Sample Grocery -$42.15, a transfer to a long account
// number -$250.00, Sample Payroll Deposit +$1,800.00); a file named "not-set-up" reads as if no API key were set up.
// Every row waits for review: nothing enters the ledger until the owner approves it.

const PDF = Buffer.from('%PDF-1.7\n% made-up sample statement\n', 'ascii');

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

async function addCard(page: Page, name: string, last4: string): Promise<void> {
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Bank or card issuer').fill('Sample Card');
  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
}

async function closeAccount(page: Page, name: string): Promise<void> {
  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
}

function lastMonthLabel(): string {
  const now = new Date();
  return new Date(now.getFullYear(), now.getMonth() - 1, 1).toLocaleDateString('en-US', { month: 'long', year: 'numeric' });
}

startInArcadeMode();
clearOfMidnight();

test('a PDF statement is read, its rows wait for review, and only the approved rows are imported', async ({ page }) => {
  const name = `E2E Pdf ${Date.now()}`;
  const last4 = randomLast4();
  const fileName = 'Sample Card Statement.pdf';
  await page.goto('/coins');
  await addCard(page, name, last4);

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles({ name: fileName, mimeType: 'application/pdf', buffer: PDF });
  await expect(panel.getByTestId('statement-format')).toHaveText('PDF');
  // No column mapping, no preview: the rows are read for review instead.
  await expect(panel.getByLabel('Date column')).toHaveCount(0);
  await expect(panel.getByRole('button', { name: 'PREVIEW' })).toHaveCount(0);

  await panel.getByRole('button', { name: 'SEND PDF FOR READING' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText(`Sent ${fileName} for reading. Its rows will wait below for your review.`);

  // The worker reads it; the panel picks the result up on its own.
  const item = panel.getByRole('listitem', { name: `PDF statement ${fileName}` });
  await expect(item.getByTestId('pdf-status')).toHaveText('needs review', { timeout: 30_000 });
  const rows = item.getByRole('table', { name: `Rows read from ${fileName}` });
  await expect(rows.getByRole('row')).toHaveCount(4);
  await expect(rows.getByLabel('Description of row 1')).toHaveValue('Sample Grocery');
  await expect(rows.getByLabel('Amount of row 1')).toHaveValue('-42.15');
  // The long account number the reader saw is masked down to its last four digits.
  await expect(rows.getByLabel('Description of row 2')).toHaveValue(/^Transfer to •+3456$/);

  // Correct one row, leave the transfer out, and check a bad amount is caught before anything is sent.
  await rows.getByLabel('Description of row 1').fill('Sample Grocery Market');
  await rows.getByLabel('Import row 2').uncheck();
  await rows.getByLabel('Amount of row 3').fill('abc');
  await item.getByRole('button', { name: 'APPROVE 2 ROWS' }).click();
  await expect(item.getByRole('alert')).toHaveText('Row 3: enter the amount, like -42.15 for money out.');
  await rows.getByLabel('Amount of row 3').fill('1800.00');
  await item.getByRole('button', { name: 'APPROVE 2 ROWS' }).click();

  await expect(panel.getByTestId('pdf-import-result')).toHaveText('Imported 2 rows, skipped 0 already imported.');
  await expect(item.getByTestId('pdf-status')).toHaveText('imported');
  await expect(item.getByTestId('pdf-finished')).toHaveText('Imported 2 rows.');

  // The approved rows are in the ledger, the left-out one is not.
  const list = page.getByRole('table', { name: 'Transactions' });
  await page.getByRole('combobox', { name: 'Account', exact: true }).selectOption({ label: `${name} •••• ${last4}` });
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: lastMonthLabel() });
  await expect(list).toContainText('Sample Grocery Market');
  await expect(list).toContainText('Sample Payroll Deposit');
  await expect(list).not.toContainText('Transfer to');

  await panel.getByRole('button', { name: 'Close import' }).click();
  await closeAccount(page, name);
});

test('without PDF reading set up, the statement says so and can be discarded', async ({ page }) => {
  const name = `E2E Pdf off ${Date.now()}`;
  const fileName = 'not-set-up statement.pdf';
  await page.goto('/coins');
  await addCard(page, name, randomLast4());

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles({ name: fileName, mimeType: 'application/pdf', buffer: PDF });
  await panel.getByRole('button', { name: 'SEND PDF FOR READING' }).click();

  const item = panel.getByRole('listitem', { name: `PDF statement ${fileName}` });
  await expect(item.getByTestId('pdf-status')).toHaveText('not set up', { timeout: 30_000 });
  await expect(item.getByTestId('pdf-not-set-up')).toHaveText('PDF reading is not set up.');
  await expect(item.getByTestId('pdf-note')).toContainText('no Claude API key');
  await expect(item.getByRole('table')).toHaveCount(0);

  await item.getByRole('button', { name: `Discard ${fileName}` }).click();
  await item.getByRole('button', { name: 'Yes, discard' }).click();
  await expect(item).toHaveCount(0);

  await panel.getByRole('button', { name: 'Close import' }).click();
  await closeAccount(page, name);
});
