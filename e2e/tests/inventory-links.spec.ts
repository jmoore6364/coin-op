import { readFile } from 'node:fs/promises';
import { expect, request, test } from '@playwright/test';

// Inventory (#26): a share link that expires, revoking it, and the document's activity (audit log). Made-up files only.

const PDF = Buffer.from('%PDF-1.4\n% Sample W-9 for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n', 'ascii');

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('share a document through a link, see it opened in the activity, and revoke it', async ({ page }) => {
  const stamp = Date.now();
  const title = `Sample W-9 ${stamp}`;

  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: 'W-9' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: `w9-${stamp}.pdf`, mimeType: 'application/pdf', buffer: PDF });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);

  const row = list.getByRole('row', { name: title, exact: true });
  // The owner downloads it once: that is in the activity as a download.
  const [download] = await Promise.all([page.waitForEvent('download'), row.getByRole('link', { name: `Download ${title}` }).click()]);
  expect((await readFile(await download.path())).equals(PDF)).toBe(true);

  await row.getByRole('button', { name: `Details of ${title}` }).click();
  const details = list.getByRole('region', { name: `Details of ${title}` });
  await expect(details).toHaveAttribute('aria-busy', 'false');
  const activity = details.getByRole('list', { name: `Activity of ${title}` });
  await expect(activity.getByTestId('vault-audit-action')).toHaveText(['Downloaded', 'Uploaded']);
  await expect(activity.getByTestId('vault-audit-item').first()).toContainText('by owner');

  // A link for the current version, 7 days by default.
  const share = details.getByRole('form', { name: `Share ${title}` });
  await expect(share.getByLabel('Lasts (days)')).toHaveValue('7');
  await share.getByRole('button', { name: 'CREATE LINK' }).click();
  const url = await details.getByTestId('vault-link-url').inputValue();
  expect(url).toMatch(/^http:\/\/localhost:\d+\/api\/documents\/shared\/[A-Za-z0-9_-]{43}$/);
  const links = details.getByRole('list', { name: `Share links of ${title}` });
  await expect(links.getByTestId('vault-link')).toHaveCount(1);
  await expect(links.getByTestId('vault-link-state')).toHaveText('active');

  // Someone else opens it: no app session, just the link.
  const stranger = await request.newContext();
  const opened = await stranger.get(url);
  expect(opened.status()).toBe(200);
  expect((await opened.body()).equals(PDF)).toBe(true);
  expect(opened.headers()['content-disposition']).toMatch(/^attachment;/);

  await details.getByRole('button', { name: `Refresh activity of ${title}` }).click();
  await expect(activity.getByTestId('vault-audit-action')).toHaveText(['Opened through a link', 'Link created', 'Downloaded', 'Uploaded']);
  await expect(activity.getByTestId('vault-audit-item').first()).toContainText('by someone with the link');
  await expect(links.getByTestId('vault-link')).toContainText('opened 1×');

  // Revoking asks first, inline; then the link is a plain 404, like one that never existed.
  await links.getByRole('button', { name: 'Revoke link' }).click();
  await links.getByRole('button', { name: 'Yes, revoke' }).click();
  await expect(links.getByTestId('vault-link-state')).toHaveText('revoked');
  await expect(activity.getByTestId('vault-audit-action').first()).toHaveText('Link revoked');
  expect((await stranger.get(url)).status()).toBe(404);
  expect((await stranger.get(url.replace(/[^/]{43}$/, 'A'.repeat(43)))).status()).toBe(404);
  await stranger.dispose();

  // The address was shown once: after a reload only the link's state is listed, never its address.
  await page.reload();
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await row.getByRole('button', { name: `Details of ${title}` }).click();
  await expect(details).toHaveAttribute('aria-busy', 'false');
  await expect(links.getByTestId('vault-link')).toHaveCount(1);
  await expect(details.getByTestId('vault-link-url')).toHaveCount(0);
});
