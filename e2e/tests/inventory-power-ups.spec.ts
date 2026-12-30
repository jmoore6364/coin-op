import { readFile } from 'node:fs/promises';
import { expect, request, test, type Page } from '@playwright/test';

// Inventory (#27): power-ups. Pin the documents people keep asking for, put them in order, and hand one out in one click:
// download, or a share link copied to the clipboard (and logged). Made-up files only.

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label} for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

test.use({ permissions: ['clipboard-read', 'clipboard-write'] });

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

async function upload(page: Page, type: string, title: string, file: Buffer) {
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: `${title}.pdf`, mimeType: 'application/pdf', buffer: file });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);
}

test('pin power-ups, order them, and copy a share link in one click', async ({ page }) => {
  const stamp = Date.now();
  const w9 = `Sample W-9 ${stamp}`;
  const coi = `Sample COI ${stamp}`;
  const w9File = pdf(`Sample W-9 ${stamp}`);

  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  const strip = page.getByRole('region', { name: 'Power-ups' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await expect(strip).toContainText('Nothing pinned yet.');

  await upload(page, 'W-9', w9, w9File);
  await upload(page, 'Certificate of insurance', coi, pdf(`Sample COI ${stamp}`));

  // Pinned from the list, in the order pinned; the list marks them.
  await list.getByRole('row', { name: w9, exact: true }).getByRole('button', { name: `Pin ${w9}` }).click();
  await list.getByRole('row', { name: coi, exact: true }).getByRole('button', { name: `Pin ${coi}` }).click();
  await expect(strip.getByTestId('power-up-title')).toHaveText([w9, coi]);
  await expect(list.getByRole('row', { name: coi, exact: true }).getByTestId('vault-power-up')).toBeVisible();

  // The certificate goes first, and stays first after a reload.
  await strip.getByRole('button', { name: `Move ${coi} earlier` }).click();
  await expect(strip.getByTestId('power-up-title')).toHaveText([coi, w9]);
  await page.reload();
  await expect(strip).toHaveAttribute('aria-busy', 'false');
  await expect(strip.getByTestId('power-up-title')).toHaveText([coi, w9]);

  // One click: the file.
  const w9Tile = strip.getByRole('listitem', { name: w9 });
  const [download] = await Promise.all([page.waitForEvent('download'), w9Tile.getByRole('link', { name: `Download ${w9}` }).click()]);
  expect((await readFile(await download.path())).equals(w9File)).toBe(true);

  // One click: a 7-day share link, on the clipboard.
  await w9Tile.getByRole('button', { name: `Copy share link of ${w9}` }).click();
  await expect(w9Tile.getByTestId('power-up-link-status')).toHaveText('Link copied. It lasts 7 days.');
  const url = await w9Tile.getByTestId('power-up-link-url').inputValue();
  expect(url).toMatch(/^http:\/\/localhost:\d+\/api\/documents\/shared\/[A-Za-z0-9_-]{43}$/);
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(url);

  const stranger = await request.newContext();
  const opened = await stranger.get(url);
  expect(opened.status()).toBe(200);
  expect((await opened.body()).equals(w9File)).toBe(true);
  await stranger.dispose();

  // The link and both downloads are in the document's activity.
  const row = list.getByRole('row', { name: w9, exact: true });
  await row.getByRole('button', { name: `Details of ${w9}` }).click();
  const details = list.getByRole('region', { name: `Details of ${w9}` });
  await expect(details).toHaveAttribute('aria-busy', 'false');
  await expect(details.getByRole('list', { name: `Activity of ${w9}` }).getByTestId('vault-audit-action')).toHaveText([
    'Opened through a link',
    'Link created',
    'Downloaded',
    'Uploaded',
  ]);
  await expect(details.getByRole('list', { name: `Share links of ${w9}` }).getByTestId('vault-link-state')).toHaveText('active');

  // Unpinned from the list: it leaves the strip, the other stays.
  await row.getByRole('button', { name: `Unpin ${w9}` }).click();
  await expect(strip.getByTestId('power-up-title')).toHaveText([coi]);
  await expect(row.getByTestId('vault-power-up')).toHaveCount(0);

  // Another player has its own power-ups.
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(strip).toHaveAttribute('aria-busy', 'false');
  await expect(strip.getByTestId('power-up-title')).toHaveCount(0);
});
