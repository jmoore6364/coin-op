import { expect, Page, test } from '@playwright/test';

// Coins (#11): statement import, CSV then OFX/QFX. Made-up sample files only.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

async function addAccount(page: Page, name: string, type: 'Checking' | 'Credit card'): Promise<void> {
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Bank or card issuer').fill('Sample Bank');
  await form.getByLabel('Last 4 digits').fill(randomLast4());
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
}

async function closeAccount(page: Page, name: string): Promise<void> {
  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
}

function file(name: string, text: string) {
  return { name, mimeType: 'text/plain', buffer: Buffer.from(text, 'utf-8') };
}

const NOVEMBER = [
  'Date,Description,Amount',
  '2026-11-28,Coffee Shop,-4.50',
  '2026-11-28,Coffee Shop,-4.50',
  '2026-11-30,XFER TO 99990000123456,-250.00',
].join('\n');

const OVERLAP = [
  'Date,Description,Amount',
  '2026-11-30,XFER TO 99990000123456,-250.00',
  '2026-12-01,Deposit,1200.00',
].join('\n');

test('import a CSV statement, then skip rows already imported', async ({ page }) => {
  const name = `E2E Import ${Date.now()}`;
  await page.goto('/coins');
  await addAccount(page, name, 'Checking');

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles(file('november.csv', NOVEMBER));
  await expect(panel.getByTestId('statement-format')).toHaveText('CSV');

  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();

  // Two identical coffees both count; the long number is cut to its last four digits.
  await expect(panel.getByTestId('preview-new')).toHaveText('3');
  const preview = panel.getByRole('table', { name: 'Statement preview' });
  await expect(preview).toContainText('XFER TO ••••3456');
  await expect(preview).not.toContainText('99990000123456');
  await expect(preview).toContainText('-$250.00');

  await panel.getByRole('button', { name: 'IMPORT 3 ROWS' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 3 rows, skipped 0 already imported.');
  await expect(panel.getByTestId('preview-new')).toHaveText('0');
  await expect(panel.getByTestId('preview-skipped')).toHaveText('3');
  await expect(panel.getByRole('button', { name: /IMPORT 0 ROWS/ })).toBeDisabled();

  // The mapping is remembered for the account; an overlapping file imports only the new row.
  await panel.getByRole('button', { name: 'Close import' }).click();
  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  await panel.getByLabel('Statement file').setInputFiles(file('nov-dec.csv', OVERLAP));
  await expect(panel.getByLabel('Date format')).toHaveValue('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await expect(panel.getByTestId('preview-new')).toHaveText('1');
  await expect(panel.getByTestId('preview-skipped')).toHaveText('1');
  await expect(preview.getByRole('row').filter({ hasText: 'XFER TO' })).toContainText('already imported');

  await panel.getByRole('button', { name: 'IMPORT 1 ROW' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 1 row, skipped 1 already imported.');

  await panel.getByRole('button', { name: 'Close import' }).click();
  await closeAccount(page, name);
});

test('import an OFX/QFX card statement', async ({ page }) => {
  const name = `E2E Card import ${Date.now()}`;
  const qfx = [
    'OFXHEADER:100',
    'DATA:OFXSGML',
    '',
    '<OFX><CREDITCARDMSGSRSV1><CCSTMTTRNRS><CCSTMTRS>',
    '<BANKTRANLIST>',
    '<STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261010<TRNAMT>-15.00<FITID>S-1<NAME>Sample Diner</STMTTRN>',
    '<STMTTRN><TRNTYPE>CREDIT<DTPOSTED>20261012<TRNAMT>100.00<FITID>S-2<NAME>Payment thank you</STMTTRN>',
    '</BANKTRANLIST></CCSTMTRS></CCSTMTTRNRS></CREDITCARDMSGSRSV1></OFX>',
  ].join('\n');

  await page.goto('/coins');
  await addAccount(page, name, 'Credit card');

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles(file('card.qfx', qfx));
  await expect(panel.getByTestId('statement-format')).toHaveText('OFX/QFX');
  // OFX needs no column mapping.
  await expect(panel.getByLabel('Date column')).toHaveCount(0);

  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await expect(panel.getByTestId('preview-new')).toHaveText('2');
  await panel.getByRole('button', { name: 'IMPORT 2 ROWS' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 2 rows, skipped 0 already imported.');

  // The same file again: every transaction id is already there.
  await panel.getByLabel('Statement file').setInputFiles(file('card-again.qfx', qfx));
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await expect(panel.getByTestId('preview-skipped')).toHaveText('2');
  await expect(panel.getByTestId('preview-new')).toHaveText('0');

  await panel.getByRole('button', { name: 'Close import' }).click();
  await closeAccount(page, name);
});
