import { expect, test } from '@playwright/test';

// Receipts (#17): upload a receipt photo or PDF for one player, list it and preview it. Made-up files only.

// A 1x1 PNG, and the smallest PDF a viewer opens.
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');
const PDF = Buffer.from('%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n', 'ascii');

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('upload a photo and a PDF, list them for this player only, and preview one', async ({ page }) => {
  const stamp = Date.now();
  const photo = `Sample Cafe ${stamp}.png`;
  const pdf = `Sample Store ${stamp}.pdf`;

  await page.goto('/home');
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: /Tickets/ }).click();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('TICKETS');

  // On a phone the photo button opens the camera.
  await expect(page.getByLabel('Take a receipt photo')).toHaveAttribute('capture', 'environment');

  await page.getByLabel('Choose receipt files').setInputFiles([
    { name: photo, mimeType: 'image/png', buffer: PNG },
    { name: pdf, mimeType: 'application/pdf', buffer: PDF },
  ]);
  await expect(page.getByTestId('uploaded')).toHaveText('Uploaded 2 receipts');

  const list = page.getByRole('region', { name: 'Receipts' });
  const photoRow = list.getByRole('row').filter({ hasText: photo });
  await expect(photoRow).toContainText('PNG image');
  // Read by the intake worker straight away (#19, receipt-reading.spec.ts); here only the upload matters.
  await expect(photoRow.getByTestId('receipt-status')).toBeVisible();
  await expect(list.getByRole('row').filter({ hasText: pdf })).toContainText('PDF');

  // The preview opens the stored file itself.
  const [preview] = await Promise.all([page.waitForEvent('popup'), photoRow.getByRole('link', { name: `Preview ${photo}` }).click()]);
  const response = await page.request.get(preview.url());
  expect(response.headers()['content-type']).toBe('image/png');
  expect(Buffer.from(await response.body()).equals(PNG)).toBe(true);
  await preview.close();

  // Receipts are per player: Personal does not see the business's.
  const player = page.getByRole('button', { name: 'Switch player (business or personal)' });
  await player.click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(player).toContainText('Personal');
  await expect(list.getByRole('row').filter({ hasText: photo })).toHaveCount(0);

  await player.click();
  await page.getByRole('menuitemradio', { name: /Acme LLC/ }).click();
  await expect(list.getByRole('row').filter({ hasText: photo })).toHaveCount(1);
});

test('a file that is not a photo or PDF is refused, whatever its name', async ({ page }) => {
  const name = `not-a-receipt-${Date.now()}.jpg`;
  await page.goto('/receipts');
  await expect(page.getByTestId('receipt-count')).toBeVisible();

  await page.getByLabel('Choose receipt files').setInputFiles({ name, mimeType: 'image/jpeg', buffer: Buffer.from('Date,Description,Amount\n', 'utf-8') });

  await expect(page.getByRole('alert')).toHaveText(`${name}: That file is not a JPEG, PNG, HEIC photo or a PDF.`);
  await expect(page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: name })).toHaveCount(0);
});
