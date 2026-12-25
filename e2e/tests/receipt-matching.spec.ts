import { expect, Page, test } from '@playwright/test';

// Receipts: matching to transactions (#20). A confirmed receipt is suggested against the same player's charge of the
// same amount posted near its date; matching it takes both off the to-do list, and unmatching puts them back. A charge
// that needs no receipt can be dismissed. In the e2e AppHost the sample reader reads every receipt as today's; the
// owner corrects the total. Made-up sample data only.

const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

/** Letters, not digits: imports mask long digit runs in descriptions (they may be account numbers). */
function letters(n: number): string {
  return String(n).replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);
}

function today(): string {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
}

async function addCardWithStatement(page: Page, name: string, last4: string, csv: string, rows: number): Promise<void> {
  await page.goto('/coins');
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
  await panel.getByLabel('Statement file').setInputFiles({ name: 'statement.csv', mimeType: 'text/plain', buffer: Buffer.from(csv, 'utf-8') });
  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await panel.getByRole('button', { name: `IMPORT ${rows} ROWS` }).click();
  await expect(panel.getByTestId('import-result')).toHaveText(`Imported ${rows} rows, skipped 0 already imported.`);
  await panel.getByRole('button', { name: 'Close import' }).click();
}

test('match a receipt to its charge, dismiss a charge that needs no receipt, then unmatch', async ({ page }) => {
  const stamp = Date.now();
  const cents = 1000 + (stamp % 8000);
  const amount = `${Math.floor(cents / 100)}.${String(cents % 100).padStart(2, '0')}`;
  const charge = `Sample Coffee charge ${letters(stamp)}`;
  const fee = `Sample Bank fee ${letters(stamp)}`;
  const card = `E2E Receipt Card ${stamp}`;
  const name = `Sample Coffee ${stamp}.png`;
  const day = today();

  await addCardWithStatement(page, card, randomLast4(), ['Date,Description,Amount', `${day},${charge},-${amount}`, `${day},${fee},-3.00`].join('\n'), 2);

  // Upload a receipt; the sample reader reads it; the owner corrects the total and confirms it.
  await page.goto('/receipts');
  await expect(page.getByTestId('receipt-count')).toBeVisible();
  await page.getByLabel('Choose receipt files').setInputFiles({ name, mimeType: 'image/png', buffer: PNG });
  const review = page.getByRole('listitem', { name: `Review ${name}` });
  await expect(review.getByTestId('review-status')).toHaveText('needs review', { timeout: 30_000 });
  await review.getByRole('button', { name: `Check ${name}` }).click();
  const form = review.getByRole('form', { name: `Figures for ${name}` });
  await form.getByLabel('Date').fill(day);
  await form.getByLabel('Total').fill(amount);
  await form.getByRole('button', { name: 'CONFIRM' }).click();
  await expect(review).toHaveCount(0);

  // The to-do list suggests the same-amount charge posted the same day.
  const toMatch = page.getByRole('listitem', { name: `Match ${name}` });
  const suggestion = toMatch.getByTestId('suggestion-row').filter({ hasText: charge });
  await expect(suggestion).toBeVisible();
  await expect(suggestion.getByTestId('suggestion-days')).toHaveText('same day');
  await expect(suggestion).toContainText(`-$${amount}`);
  // The fee is a different amount: never suggested for this receipt.
  await expect(toMatch.getByTestId('suggestion-row').filter({ hasText: fee })).toHaveCount(0);

  const charges = page.getByRole('table', { name: 'Charges without a receipt' });
  await expect(charges.getByRole('row').filter({ hasText: charge })).toHaveCount(1);
  await expect(charges.getByRole('row').filter({ hasText: fee })).toHaveCount(1);

  // Match: the receipt and the charge leave the to-do list; the receipt shows its charge.
  await toMatch.getByRole('button', { name: `Match ${name} to ${charge}` }).click();
  await expect(toMatch).toHaveCount(0);
  await expect(charges.getByRole('row').filter({ hasText: charge })).toHaveCount(0);
  const receiptRow = () => page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: name });
  await expect(receiptRow().getByTestId('receipt-matched')).toHaveText('matched');
  await expect(receiptRow().getByTestId('receipt-charge')).toContainText(charge);

  // Still matched after a reload: the Documents module marked it.
  await expect(async () => {
    await page.reload();
    await expect(receiptRow().getByTestId('receipt-matched')).toHaveText('matched', { timeout: 1_000 });
  }).toPass({ timeout: 20_000 });

  // A bank fee needs no receipt: dismiss it, then bring it back.
  await charges.getByRole('button', { name: `No receipt needed for ${fee}` }).click();
  await expect(charges.getByRole('row').filter({ hasText: fee })).toHaveCount(0);
  await page.getByText(/Marked as needing no receipt/).click();
  const dismissed = page.getByRole('list', { name: 'Charges that need no receipt' });
  await expect(dismissed.getByRole('listitem').filter({ hasText: fee })).toHaveCount(1);
  await dismissed.getByRole('button', { name: `Needs a receipt: ${fee}` }).click();
  await expect(charges.getByRole('row').filter({ hasText: fee })).toHaveCount(1);

  // Unmatch, with an inline confirm: both come back on the to-do list.
  await receiptRow().getByRole('button', { name: `Unmatch ${name}` }).click();
  await receiptRow().getByRole('button', { name: 'Yes, unmatch' }).click();
  await expect(receiptRow().getByTestId('receipt-matched')).toHaveCount(0);
  await expect(page.getByRole('listitem', { name: `Match ${name}` }).getByTestId('suggestion-row').filter({ hasText: charge })).toBeVisible();
  await expect(charges.getByRole('row').filter({ hasText: charge })).toHaveCount(1);
});
