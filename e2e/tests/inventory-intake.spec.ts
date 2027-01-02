import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';

// AI intake of Inventory documents (#47, #48). Every upload that is not a personal ID goes to the intake worker with a short-lived
// read link. In the e2e AppHost the worker uses its sample document reader (made-up fields, never a call to the Claude API),
// which takes the kind from the file name: the status goes from "Waiting to be read" to "Read - needs review" on its own, and
// "What was read" shows the fields and suggested deadlines. A file that looks like a personal ID keeps nothing read, and
// personal IDs are never sent. Long numbers read (an SSN, an account number) keep only their last four digits (#49). When
// the Claude API stays down, the worker retries, then gives up and says why (#52).
// Made-up files and numbers only.

const PDF = Buffer.from('%PDF-1.4\n% Sample W-9 for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n', 'ascii');

/** A unique tag made of letters only, so an ID document's title never looks like it holds an ID number. */
const tag = () => Date.now().toString().replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

startInArcadeMode();

async function upload(page: Page, type: string, title: string, fileName: string, buffer: Buffer = PDF): Promise<void> {
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: fileName, mimeType: 'application/pdf', buffer });
  const uploaded = page.waitForResponse((r) => /\/api\/documents\/vault\?/.test(r.url()) && r.request().method() === 'POST');
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  // Sent to the worker as it was saved.
  const saved = await uploaded;
  expect(saved.status()).toBe(201);
  expect((await saved.json()).intakeStatus).toBe('Waiting');
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);
}

test('an upload is read on its own, shows what was read, and can be read again', async ({ page }) => {
  // Two round trips through the worker: more than the default 30 seconds on a slow machine.
  test.setTimeout(90_000);
  const title = `Sample W-9 ${Date.now()}`;
  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await upload(page, 'W-9', title, 'sample-w9.pdf');

  // The page looks again on its own until the worker's answer is in.
  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });
  await expect(row.getByTestId('vault-intake-kind')).toHaveText('Looks like: W-9');

  await row.getByRole('button', { name: `What was read from ${title}` }).click();
  const reading = list.getByRole('region', { name: `What was read from ${title}` });
  await expect(reading.getByTestId('vault-read-label')).toHaveText(['Name', 'Business name', 'Tax classification', 'Tax ID', 'Signed']);
  await expect(reading.getByTestId('vault-read-value').nth(1)).toHaveText('Acme LLC');
  // Only the last four digits of the tax ID are ever kept.
  await expect(reading.getByTestId('vault-read-value').nth(3)).toHaveText('ending 1234');
  await expect(reading.getByTestId('vault-read-deadline')).toContainText('Check the W-9 is current: Acme LLC');
  await expect(reading).toContainText('Suggestions only');

  // Read again: it goes back to the worker with a fresh link and comes back the same way.
  const sent = page.waitForResponse((r) => r.url().includes('/read-again') && r.request().method() === 'POST');
  await row.getByRole('button', { name: `Read ${title} again` }).click();
  const again = await sent;
  expect(again.status()).toBe(202);
  expect((await again.json()).intakeStatus).toBe('Waiting');
  await expect(row.getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });

  // Still there after a reload: it was saved.
  await page.reload();
  await expect(page.getByRole('region', { name: 'Documents' }).getByRole('row', { name: title, exact: true }).getByTestId('vault-intake-kind')).toHaveText(
    'Looks like: W-9',
  );
});

test('a contract suggests its notice and end dates; an unreadable file says why', async ({ page }) => {
  test.setTimeout(90_000);
  const stamp = Date.now();
  const contract = `Sample contract ${stamp}`;
  const unreadable = `Sample scan ${stamp}`;
  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  await upload(page, 'Contract', contract, 'sample-contract.pdf');
  const row = list.getByRole('row', { name: contract, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });
  await expect(row.getByTestId('vault-intake-kind')).toHaveText('Looks like: Contract');
  await row.getByRole('button', { name: `What was read from ${contract}` }).click();
  const reading = list.getByRole('region', { name: `What was read from ${contract}` });
  await expect(reading.getByTestId('vault-read-value').first()).toHaveText('Sample Client');
  await expect(reading).toContainText('$2,500.00');
  await expect(reading.getByTestId('vault-read-deadline')).toHaveCount(2);
  await expect(reading.getByTestId('vault-read-deadline').first()).toContainText('Give notice: Sample consulting agreement');
  await expect(reading.getByTestId('vault-read-deadline').last()).toContainText('Contract ends: Sample consulting agreement');
  // Hidden again on a second click.
  await row.getByRole('button', { name: `What was read from ${contract}` }).click();
  await expect(reading).toHaveCount(0);

  await upload(page, 'Other', unreadable, 'unreadable-scan.pdf');
  const other = list.getByRole('row', { name: unreadable, exact: true });
  await expect(other.getByTestId('vault-intake')).toHaveText("Couldn't read", { timeout: 30_000 });
  await expect(other.getByTestId('vault-intake-note')).toHaveText('The sample reader could not read this one.');
  await expect(other.getByRole('button', { name: `What was read from ${unreadable}` })).toHaveCount(0);
});

test('when the Claude API stays down the worker gives up after its retries, says why, and Read again reads it', async ({ page }) => {
  // #52: the sample reader acts out an outage for a file named "outage": every try of the first request fails, the request
  // is dead-lettered and the document shows "Couldn't read" with the reason. Read again (a new request) is read as usual.
  test.setTimeout(90_000);
  const title = `Sample W-9 outage ${Date.now()}`;
  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await upload(page, 'W-9', title, 'sample-outage-w9.pdf');

  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText("Couldn't read", { timeout: 30_000 });
  await expect(row.getByTestId('vault-intake-note')).toHaveText(
    'The Claude API was busy or could not be reached, even after several tries. Use Read again.',
  );
  await expect(row.getByRole('button', { name: `What was read from ${title}` })).toHaveCount(0);

  const sent = page.waitForResponse((r) => r.url().includes('/read-again') && r.request().method() === 'POST');
  await row.getByRole('button', { name: `Read ${title} again` }).click();
  expect((await sent).status()).toBe(202);
  await expect(row.getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });
  await expect(row.getByTestId('vault-intake-kind')).toHaveText('Looks like: W-9');
});

test('a file that looks like a personal ID keeps nothing read', async ({ page }) => {
  const title = `Sample scan ${tag()}`;
  await page.goto('/inventory');
  await switchPlayer(page, 'Personal');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  // Filed as Other, so it is sent; the reader says it looks like a passport and stops there.
  await upload(page, 'Other', title, 'owner-passport-scan.pdf');

  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText('Skipped (personal ID)', { timeout: 30_000 });
  await expect(row.getByTestId('vault-intake-note')).toHaveText(
    'This looks like a personal ID, so nothing was read from it or kept. Enter its expiry date yourself.',
  );
  await expect(row.getByTestId('vault-intake-kind')).toHaveCount(0);
  await expect(row.getByRole('button', { name: `What was read from ${title}` })).toHaveCount(0);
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

test('an SSN or account number read from a document shows only its last four digits', async ({ page }) => {
  test.setTimeout(90_000);
  const title = `Sample letter ${tag()}`;
  // The sample reader takes an Other document's title from this line, as if it had read it from the page. Made-up numbers:
  // 000 is never the first group of an SSN.
  const letter = Buffer.from(
    '%PDF-1.4\n% COINOP-TITLE: Sample letter SSN 000-45-6789 acct 0001234567\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n' +
      '2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n',
    'ascii',
  );
  await page.goto('/inventory');
  await switchPlayer(page, 'Acme LLC');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await upload(page, 'Other', title, 'sample-letter.pdf', letter);

  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });
  await row.getByRole('button', { name: `What was read from ${title}` }).click();
  const reading = list.getByRole('region', { name: `What was read from ${title}` });
  await expect(reading.getByTestId('vault-read-value').first()).toHaveText('Sample letter SSN •••-••-6789 acct ••••••4567');
  await expect(reading.getByTestId('vault-read-masked')).toContainText('keep only their last four digits');
  // The whole numbers are nowhere on the page, nor in what the API sent.
  await expect(page.locator('body')).not.toContainText('000-45-6789');
  await expect(page.locator('body')).not.toContainText('0001234567');

  const me = await (await page.request.get('/api/me')).json();
  const acme = me.entities.find((e: { name: string }) => e.name === 'Acme LLC');
  const listed = await page.request.get(`/api/documents/vault?entityId=${acme.id}`);
  expect(listed.ok()).toBe(true);
  const body = await listed.text();
  expect(body).not.toContain('000-45-6789');
  expect(body).not.toContain('0001234567');
  expect(body).toContain('Sample letter SSN •••-••-6789 acct ••••••4567');
});
