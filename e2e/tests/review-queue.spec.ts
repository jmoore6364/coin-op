import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';

// The review queue (Loot / To review, #50). The worker's answer comes back as DocumentClassified plus one DeadlineSuggested
// per deadline, and nothing becomes a record until the owner confirms it. Confirming a contract files it in Inventory, adds
// only the deadlines kept to Levels ("from Inventory") and starts a DRAFT contract in Worlds under the client picked or
// named. Rejecting files nothing. In the e2e AppHost the worker's sample reader takes the kind from the file name, so
// "sample-contract.pdf" reads as a contract. Made-up names and files only.

const ACME = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';

const PDF = Buffer.from('%PDF-1.4\n% Sample contract for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n', 'ascii');

/** A unique tag of letters only: digits in a title read back would be masked like any long number. */
const tag = () => Date.now().toString().replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);

startInArcadeMode();

/** Uploads a file as Other under Acme LLC and waits until the worker has read it. */
async function uploadAndWaitForReading(page: Page, title: string, fileName: string): Promise<void> {
  await page.goto('/inventory');
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText('Acme LLC');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: 'Other' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: fileName, mimeType: 'application/pdf', buffer: PDF });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);
  await expect(list.getByRole('row', { name: title, exact: true }).getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });
}

test('confirming a contract files it, adds only the deadlines kept and starts a draft contract', async ({ page }) => {
  test.setTimeout(90_000);
  const t = tag();
  const scan = `Sample scan ${t}`;
  const filed = `Sample agreement ${t}`;
  const client = `Sample Client ${t}`;
  const notice = `Give notice ${t}`;
  const ends = `Contract ends ${t}`;

  await uploadAndWaitForReading(page, scan, 'sample-contract.pdf');
  // Inventory says where to confirm it.
  const row = page.getByRole('region', { name: 'Documents' }).getByRole('row', { name: scan, exact: true });
  await row.getByRole('button', { name: `What was read from ${scan}` }).click();
  await expect(page.getByTestId('vault-read-review')).toHaveText('Loot');

  // Home counts what waits in the queue, and opens it.
  await page.goto('/home');
  const panel = page.getByRole('region', { name: 'Needs you this week' });
  await expect(panel).toHaveAttribute('aria-busy', 'false');
  const waiting = panel
    .getByRole('listitem')
    .filter({ hasText: /documents? to review/ })
    .filter({ has: page.getByTestId('needs-you-player').getByText('Acme LLC', { exact: true }) });
  await expect(waiting).toHaveCount(1);
  await expect(waiting.getByTestId('needs-you-source')).toHaveText('Loot');
  await waiting.getByRole('link').click();
  await expect(page).toHaveURL(/\/review$/);
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('LOOT');

  // The item: the document, its kind, the fields read with how sure, and the suggested deadlines.
  const card = page.getByRole('article', { name: `Review ${scan}` });
  await expect(card.getByTestId('review-kind')).toHaveText('Looks like: Contract');
  await expect(card.getByRole('definition').filter({ hasText: 'Sample Client' })).toHaveCount(1);
  await expect(card).toContainText('$2,500.00');
  await expect(card).toContainText('% sure');
  await expect(card.getByTestId('review-suggestion')).toHaveCount(2);

  // Confirm with edits: a new client, a new title, one deadline renamed and the other left out.
  await card.getByRole('button', { name: `Review ${scan}` }).click();
  const form = page.getByRole('form', { name: `Confirm ${scan}` });
  await expect(form.getByRole('combobox', { name: 'Kind' })).toHaveValue('Contract');
  await form.getByLabel('Title', { exact: true }).first().fill(filed);
  const deadlines = form.getByTestId('review-deadline');
  await expect(deadlines).toHaveCount(2);
  await deadlines.nth(0).getByLabel('Title').fill(notice);
  await deadlines.nth(1).getByLabel('Title').fill(ends);
  await deadlines.nth(1).getByRole('checkbox').uncheck();
  await form.getByRole('combobox', { name: 'Client', exact: true }).selectOption({ label: 'A new client' });
  await form.getByLabel("New client's name").fill(client);
  await form.getByLabel('Contract title').fill(filed);
  await expect(form.getByTestId('review-hint')).toContainText('It is not signed');
  await form.getByRole('button', { name: 'Confirm and file' }).click();
  await expect(page.getByTestId('review-done')).toHaveText(`Filed ${filed}: 1 deadline added to Levels, draft contract started in Worlds.`);
  await expect(card).toHaveCount(0);

  // Levels: the deadline kept, from Inventory; the one left out is not there.
  const deadlinesOf = async () =>
    ((await (await page.request.get(`/api/deadlines?entityId=${ACME}`)).json()) as { title: string; sourceModule: string | null }[]).filter((d) =>
      d.title.includes(t),
    );
  await expect.poll(async () => (await deadlinesOf()).map((d) => [d.title, d.sourceModule]), { timeout: 15_000 }).toEqual([[notice, 'Documents']]);
  await page.goto('/levels');
  const levels = page.getByRole('region', { name: 'Deadlines' });
  await expect(levels).toHaveAttribute('aria-busy', 'false');
  await expect(levels.getByRole('row').filter({ hasText: notice }).getByTestId('deadline-source')).toHaveText('from Inventory');
  await expect(levels.getByRole('row').filter({ hasText: ends })).toHaveCount(0);

  // Worlds: a new client with a draft contract, never signed.
  await expect
    .poll(async () => ((await (await page.request.get(`/api/clients?entityId=${ACME}`)).json()) as { name: string }[]).some((c) => c.name === client), {
      timeout: 15_000,
    })
    .toBe(true);
  await page.goto('/worlds');
  const clients = page.getByRole('region', { name: 'Clients' });
  await expect(clients).toHaveAttribute('aria-busy', 'false');
  await clients.getByRole('button', { name: `Open ${client}` }).click();
  const detail = page.getByRole('region', { name: `Contracts of ${client}` });
  await expect(detail).toHaveAttribute('aria-busy', 'false');
  const contract = detail.getByRole('row').filter({ hasText: filed });
  await expect(contract.getByTestId('contract-status')).toHaveText('Draft');
  await expect(contract.getByTestId('contract-terms')).toHaveText('$2,500.00 monthly, due on day 1');

  // Inventory: filed as a contract under its new title.
  await page.goto('/inventory');
  const docs = page.getByRole('region', { name: 'Documents' });
  await expect(docs).toHaveAttribute('aria-busy', 'false');
  await expect(docs.getByRole('row', { name: filed, exact: true }).getByTestId('vault-intake')).toHaveText('Filed');
  await expect(docs.getByRole('row', { name: scan, exact: true })).toHaveCount(0);
});

test('rejecting what was read files nothing', async ({ page }) => {
  test.setTimeout(60_000);
  const scan = `Sample scan ${tag()}`;
  await uploadAndWaitForReading(page, scan, 'sample-receipt.pdf');

  await page.goto('/review');
  // Plain words too.
  await page.getByLabel('Arcade mode').uncheck();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('TO REVIEW');
  const card = page.getByRole('article', { name: `Review ${scan}` });
  await expect(card.getByTestId('review-kind')).toHaveText('Looks like: Receipt');
  await card.getByRole('button', { name: `Review ${scan}` }).click();
  // A receipt is only filed here; matching it to a charge is done under Receipts.
  await expect(page.getByRole('form', { name: `Confirm ${scan}` }).getByTestId('review-hint')).toContainText('Receipts');

  await card.getByRole('button', { name: `Reject ${scan}` }).click();
  const rejected = page.waitForResponse((r) => r.url().includes('/reject') && r.request().method() === 'POST');
  await card.getByRole('button', { name: 'Yes, reject' }).click();
  expect((await rejected).status()).toBe(200);
  await expect(page.getByTestId('review-done')).toHaveText(`Rejected what was read from ${scan}. Nothing was filed.`);
  await expect(card).toHaveCount(0);
  await page.getByLabel('Arcade mode').check();

  await page.goto('/inventory');
  const docs = page.getByRole('region', { name: 'Documents' });
  await expect(docs).toHaveAttribute('aria-busy', 'false');
  await expect(docs.getByRole('row', { name: scan, exact: true }).getByTestId('vault-intake')).toHaveText('Rejected');
});
