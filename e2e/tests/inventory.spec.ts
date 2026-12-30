import { readFile } from 'node:fs/promises';
import { expect, test } from '@playwright/test';

// Inventory (#25): upload a document with a type, a title and an expiry date for one player, download it back, add a new
// version, and delete it. Files are encrypted at rest by the API; the download is the original. Made-up files only.

const PDF = Buffer.from('%PDF-1.4\n% Sample certificate of insurance for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n', 'ascii');
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('upload a document with type and expiry, download it, add a version, and delete it', async ({ page }) => {
  const stamp = Date.now();
  const title = `Sample COI ${stamp}`;

  await page.goto('/home');
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: /Inventory/ }).click();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('INVENTORY');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: 'Certificate of insurance' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Expires on (optional)').fill('2027-06-30');
  await form.getByLabel('Choose a document file').setInputFiles({ name: `coi-${stamp}.pdf`, mimeType: 'application/pdf', buffer: PDF });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);

  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-type')).toHaveText('Certificate of insurance');
  await expect(row.getByTestId('vault-expiry')).toContainText('Jun 30, 2027');
  await expect(row.getByTestId('vault-version')).toContainText('v1');
  await expect(row.getByTestId('vault-version')).toContainText('PDF');

  // The download is the file as uploaded (stored encrypted, decrypted on the way out), as an attachment.
  const [download] = await Promise.all([page.waitForEvent('download'), row.getByRole('link', { name: `Download ${title}` }).click()]);
  expect(download.suggestedFilename()).toBe(`coi-${stamp}.pdf`);
  expect((await readFile(await download.path())).equals(PDF)).toBe(true);
  const href = (await row.getByRole('link', { name: `Download ${title}` }).getAttribute('href'))!;
  const response = await page.request.get(href);
  expect(response.headers()['content-type']).toBe('application/pdf');
  expect(response.headers()['content-disposition']).toMatch(/^attachment;/);

  // A renewed certificate: a new version with a new expiry date becomes the current one.
  await row.getByRole('button', { name: `Upload a new version of ${title}` }).click();
  const versionForm = list.getByRole('form', { name: `New version of ${title}` });
  await versionForm.getByLabel(`New version file for ${title}`).setInputFiles({ name: `coi-${stamp}-renewed.png`, mimeType: 'image/png', buffer: PNG });
  await versionForm.getByLabel('New expiry date (optional)').fill('2028-06-30');
  await versionForm.getByRole('button', { name: 'UPLOAD VERSION' }).click();
  await expect(row.getByTestId('vault-version')).toContainText('v2');
  await expect(row.getByTestId('vault-version')).toContainText('PNG image');
  await expect(row.getByTestId('vault-expiry')).toContainText('Jun 30, 2028');

  // The first version is still there to download.
  await row.getByRole('button', { name: `Versions of ${title}` }).click();
  const versions = list.getByRole('list', { name: `Versions of ${title}` });
  await expect(versions.getByTestId('vault-version-item')).toHaveCount(2);
  const [first] = await Promise.all([page.waitForEvent('download'), versions.getByRole('link', { name: `Download version 1 of ${title}` }).click()]);
  expect((await readFile(await first.path())).equals(PDF)).toBe(true);

  // Per player: Personal's Inventory does not show it.
  const player = page.getByRole('button', { name: 'Switch player (business or personal)' });
  await player.click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(player).toContainText('Personal');
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await expect(list.getByRole('row', { name: title, exact: true })).toHaveCount(0);

  await player.click();
  await page.getByRole('menuitemradio', { name: /Acme LLC/ }).click();
  await expect(row).toHaveCount(1);

  // Deleting asks first, inline.
  await row.getByRole('button', { name: `Delete ${title}` }).click();
  await row.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(list.getByRole('row', { name: title, exact: true })).toHaveCount(0);
  await page.reload();
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await expect(list.getByRole('row', { name: title, exact: true })).toHaveCount(0);
});

test('a file that is not a PDF, image or office document is refused, whatever its name', async ({ page }) => {
  const name = `not-a-document-${Date.now()}.pdf`;
  await page.goto('/inventory');
  await expect(page.getByRole('region', { name: 'Documents' })).toHaveAttribute('aria-busy', 'false');

  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: 'W-9' });
  await form.getByLabel('Choose a document file').setInputFiles({ name, mimeType: 'application/pdf', buffer: Buffer.from('<html><script>alert(1)</script></html>', 'utf-8') });
  await form.getByRole('button', { name: 'UPLOAD' }).click();

  await expect(form.getByRole('alert')).toHaveText('That file is not a PDF, PNG or JPEG image, or a Word, Excel or PowerPoint document.');
  await expect(page.getByRole('region', { name: 'Documents' }).getByRole('row', { name: 'not-a-document' })).toHaveCount(0);
});
