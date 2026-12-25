import { expect, test } from '@playwright/test';

// Receipts: reading in the intake worker (#19). In the e2e AppHost the worker uses its sample reader (made-up
// figures, never the Claude API): any receipt reads as "Sample Coffee Co", today, $12.50; a file named
// "unreadable" is left for manual entry. The owner confirms or corrects the figures in the review queue.

const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('a read receipt waits for review, and the owner corrects the total and confirms it', async ({ page }) => {
  const name = `Sample Lunch ${Date.now()}.png`;
  await page.goto('/receipts');
  await expect(page.getByTestId('receipt-count')).toBeVisible();

  await page.getByLabel('Choose receipt files').setInputFiles({ name, mimeType: 'image/png', buffer: PNG });
  await expect(page.getByTestId('uploaded')).toHaveText(`Uploaded ${name}`);

  // The worker reads it; the page picks the result up on its own.
  const item = page.getByRole('listitem', { name: `Review ${name}` });
  await expect(item.getByTestId('review-status')).toHaveText('needs review', { timeout: 30_000 });
  await expect(item.getByTestId('suggestion')).toContainText('Sample Coffee Co');
  await expect(item.getByTestId('suggested-total')).toHaveText('$12.50');
  await expect(item).toContainText('90% sure');
  // A card number the reader saw is masked down to its last four digits.
  await expect(item.getByTestId('read-note')).toHaveText('Card ending •••• •••• •••• 4242');

  await item.getByRole('button', { name: `Check ${name}` }).click();
  const form = item.getByRole('form', { name: `Figures for ${name}` });
  await expect(form.getByLabel('Merchant')).toHaveValue('Sample Coffee Co');
  await expect(form.getByLabel('Total')).toHaveValue('12.50');
  await form.getByLabel('Total').fill('');
  await form.getByRole('button', { name: 'CONFIRM' }).click();
  await expect(form.getByRole('alert')).toHaveText('Enter the total, like 12.50.');

  await form.getByLabel('Total').fill('13.75');
  await form.getByRole('button', { name: 'CONFIRM' }).click();
  await expect(item).toHaveCount(0);

  const row = page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: name });
  await expect(row.getByTestId('receipt-status')).toHaveText('confirmed');
  await expect(row.getByTestId('receipt-merchant')).toHaveText('Sample Coffee Co');
  await expect(row.getByTestId('receipt-total')).toHaveText('$13.75');

  // Still confirmed after a reload: it was saved.
  await page.reload();
  await expect(page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: name }).getByTestId('receipt-status')).toHaveText('confirmed');
});

test('a receipt that cannot be read is entered by hand, and can be sent for reading again', async ({ page }) => {
  const name = `unreadable ${Date.now()}.png`;
  await page.goto('/receipts');
  await expect(page.getByTestId('receipt-count')).toBeVisible();

  await page.getByLabel('Choose receipt files').setInputFiles({ name, mimeType: 'image/png', buffer: PNG });

  const item = page.getByRole('listitem', { name: `Review ${name}` });
  await expect(item.getByTestId('review-status')).toHaveText('enter by hand', { timeout: 30_000 });
  await expect(item.getByTestId('read-note')).toHaveText('The sample reader could not read this one.');

  // Read again: it goes back to the worker and comes back the same way.
  // Wait for the request and the list it reloads, so the old status is not mistaken for the new one.
  const sent = page.waitForResponse((r) => r.url().includes('/read-again') && r.request().method() === 'POST');
  const reloaded = page.waitForResponse((r) => /\/api\/documents\/receipts\?/.test(r.url()) && r.request().method() === 'GET');
  await item.getByRole('button', { name: `Read ${name} again` }).click();
  expect((await sent).status()).toBe(202);
  await reloaded;
  await expect(item.getByTestId('review-status')).toHaveText('enter by hand', { timeout: 30_000 });
  await expect(page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: name }).getByTestId('receipt-status')).toHaveText(
    'enter by hand',
  );

  await item.getByRole('button', { name: `Enter ${name}` }).click();
  const form = item.getByRole('form', { name: `Figures for ${name}` });
  await expect(form.getByLabel('Merchant')).toHaveValue('');
  await form.getByLabel('Merchant').fill('Sample Hardware');
  await form.getByLabel('Date').fill('2026-12-01');
  await form.getByLabel('Total').fill('42');
  await form.getByRole('button', { name: 'CONFIRM' }).click();
  await expect(item).toHaveCount(0);

  const row = page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: name });
  await expect(row.getByTestId('receipt-status')).toHaveText('confirmed');
  await expect(row.getByTestId('receipt-merchant')).toHaveText('Sample Hardware');
  await expect(row.getByTestId('receipt-total')).toHaveText('$42.00');
  await expect(row).toContainText('Dec 1, 2026');
});
