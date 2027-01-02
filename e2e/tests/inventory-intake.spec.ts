import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';

// AI intake of Inventory documents (#47). Every upload that is not a personal ID goes to the intake worker with a short-lived
// read link. In the e2e AppHost no document reader is set up yet (#48), so the worker fetches the file and answers "nothing
// read": the status goes from "Waiting to be read" to "Couldn't read" on its own. Personal IDs are never sent. Made-up files only.

const PDF = Buffer.from('%PDF-1.4\n% Sample W-9 for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n', 'ascii');

/** A unique tag made of letters only, so an ID document's title never looks like it holds an ID number. */
const tag = () => Date.now().toString().replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

startInArcadeMode();

test('an upload waits to be read, then shows what the worker said, and can be read again', async ({ page }) => {
  const title = `Sample W-9 ${Date.now()}`;
  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: 'W-9' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: 'sample-w9.pdf', mimeType: 'application/pdf', buffer: PDF });
  const uploaded = page.waitForResponse((r) => /\/api\/documents\/vault\?/.test(r.url()) && r.request().method() === 'POST');
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  // Sent to the worker as it was saved.
  const saved = await uploaded;
  expect(saved.status()).toBe(201);
  expect((await saved.json()).intakeStatus).toBe('Waiting');
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);

  // The page looks again on its own until the worker's answer is in.
  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText("Couldn't read", { timeout: 30_000 });
  await expect(row.getByTestId('vault-intake-note')).toHaveText('Automatic reading of documents is not set up yet.');

  // Read again: it goes back to the worker with a fresh link and comes back the same way.
  const sent = page.waitForResponse((r) => r.url().includes('/read-again') && r.request().method() === 'POST');
  await row.getByRole('button', { name: `Read ${title} again` }).click();
  const again = await sent;
  expect(again.status()).toBe(202);
  expect((await again.json()).intakeStatus).toBe('Waiting');
  await expect(row.getByTestId('vault-intake')).toHaveText("Couldn't read", { timeout: 30_000 });

  // Still there after a reload: it was saved.
  await page.reload();
  await expect(page.getByRole('region', { name: 'Documents' }).getByRole('row', { name: title, exact: true }).getByTestId('vault-intake')).toHaveText(
    "Couldn't read",
  );
});

test('a personal ID is never sent to be read', async ({ page }) => {
  const title = `Owner passport ${tag()}`;
  await page.goto('/inventory');
  await switchPlayer(page, 'Personal');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: 'Passport' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: 'scan.pdf', mimeType: 'application/pdf', buffer: PDF });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);

  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText('Skipped (personal ID)');
  await expect(row.getByRole('button', { name: `Read ${title} again` })).toHaveCount(0);
});
