import { readFile } from 'node:fs/promises';
import { expect, Page, test } from '@playwright/test';

// Coins (#22): the ledger export for the accountant. The selected player's month (or date range) downloads as a
// CSV with only that player's rows. Made-up sample data only, in May 2037, a month no other test uses.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

async function addCardWithStatement(page: Page, name: string, last4: string, rows: string[]): Promise<void> {
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Bank or card issuer').fill('Sample Card');
  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();

  const csv = ['Date,Description,Amount', ...rows].join('\n');
  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles({ name: 'may.csv', mimeType: 'text/plain', buffer: Buffer.from(csv, 'utf-8') });
  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await panel.getByRole('button', { name: `IMPORT ${rows.length} ROW${rows.length === 1 ? '' : 'S'}` }).click();
  await expect(panel.getByTestId('import-result')).toHaveText(`Imported ${rows.length} row${rows.length === 1 ? '' : 's'}, skipped 0 already imported.`);
  await panel.getByRole('button', { name: 'Close import' }).click();
}

async function download(page: Page): Promise<{ name: string; text: string }> {
  const section = page.getByRole('region', { name: /Score sheet|Export for the accountant/ });
  const waiting = page.waitForEvent('download');
  await section.getByRole('button', { name: 'DOWNLOAD CSV' }).click();
  const file = await waiting;
  const text = await readFile((await file.path())!, 'utf-8');
  await expect(section.getByTestId('export-result')).toHaveText(`Downloaded ${file.suggestedFilename()}.`);
  return { name: file.suggestedFilename(), text: text.replace(/^\uFEFF/, '') };
}

test('the selected player exports its month and a date range as CSV, with no other player rows', async ({ page }) => {
  const stamp = Date.now();
  const personalCard = `E2E Export Personal ${stamp}`;
  const businessCard = `E2E Export Business ${stamp}`;
  const personalLast4 = randomLast4();
  const businessLast4 = randomLast4();

  await page.goto('/coins');
  await switchPlayer(page, 'Personal');
  await addCardWithStatement(page, personalCard, personalLast4, ['2037-05-03,Sample Grocer,-40.00']);
  await switchPlayer(page, 'Acme LLC');
  await addCardWithStatement(page, businessCard, businessLast4, ['2037-05-04,Sample Office Supply,-89.99', '2037-06-02,Sample Hosting,-30.00']);

  const section = page.getByRole('region', { name: /Score sheet|Export for the accountant/ });
  await expect(section).toContainText('Acme LLC');
  await section.getByLabel('Month to export').fill('2037-05');
  const month = await download(page);

  expect(month.name).toBe('Acme-LLC-2037-05.csv');
  const lines = month.text.trim().split(/\r?\n/);
  expect(lines[0]).toBe('Date,Account,Description,Category,Amount,Receipt matched,Transfer type');
  const mine = lines.filter((l) => l.includes(businessCard));
  expect(mine).toEqual([`2037-05-04,${businessCard} x${businessLast4},Sample Office Supply,,-89.99,no,`]);
  expect(month.text).not.toContain(personalCard);
  expect(month.text).not.toContain('Sample Grocer');
  expect(month.text).not.toContain('Sample Hosting');

  // A date range across the two months.
  await section.getByRole('combobox', { name: 'Period', exact: true }).selectOption({ label: 'Date range' });
  await section.getByLabel('From', { exact: true }).fill('2037-05-01');
  await section.getByLabel('To', { exact: true }).fill('2037-06-30');
  const range = await download(page);
  expect(range.name).toBe('Acme-LLC-2037-05-01-to-2037-06-30.csv');
  expect(range.text.split(/\r?\n/).filter((l) => l.includes(businessCard))).toHaveLength(2);
  expect(range.text).not.toContain('Sample Grocer');

  // The last day before the first is refused before anything is asked of the API.
  await section.getByLabel('To', { exact: true }).fill('2037-04-30');
  await section.getByRole('button', { name: 'DOWNLOAD CSV' }).click();
  await expect(section.getByRole('alert')).toHaveText('The last day comes before the first.');

  // Personal gets only its own rows.
  await switchPlayer(page, 'Personal');
  await section.getByRole('combobox', { name: 'Period', exact: true }).selectOption({ label: 'One month' });
  await section.getByLabel('Month to export').fill('2037-05');
  const personal = await download(page);
  expect(personal.name).toBe('Personal-2037-05.csv');
  expect(personal.text).toContain(`2037-05-03,${personalCard} x${personalLast4},Sample Grocer,,-40.00,no,`);
  expect(personal.text).not.toContain(businessCard);
});
