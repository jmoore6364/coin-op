import { expect, test } from '@playwright/test';

// Levels (#33): an expiring Inventory document and a Lives renewal become Renewal deadlines, once. "Check now" asks at once
// instead of waiting for the sweeps. Made-up names and files only.

const ACME = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label} for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

function day(offset: number): string {
  const d = new Date();
  d.setDate(d.getDate() + offset);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('expiring documents and renewals become levels, once', async ({ page }) => {
  const stamp = Date.now();
  const coi = `Sample COI ${stamp}`;
  const vendor = `Sample Hosting ${stamp}`;

  // An Inventory document that runs out in 12 days.
  await page.goto('/inventory');
  await expect(page.getByRole('region', { name: 'Documents' })).toHaveAttribute('aria-busy', 'false');
  const upload = page.getByRole('form', { name: 'Upload a document' });
  await upload.getByLabel('Type').selectOption({ label: 'Certificate of insurance' });
  await upload.getByLabel('Title').fill(coi);
  await upload.getByLabel('Expires on (optional)').fill(day(12));
  await upload.getByLabel('Choose a document file').setInputFiles({ name: 'coi.pdf', mimeType: 'application/pdf', buffer: pdf(coi) });
  await upload.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${coi}`);

  // A Lives subscription that bills in 3 days.
  const created = await page.request.post('/api/subscriptions', {
    data: {
      entityId: ACME,
      details: { vendor, plan: null, priceCents: 900, billingCycle: 'Monthly', nextBillDate: day(3), lastUsedOn: day(-1) },
    },
  });
  expect(created.status()).toBe(201);
  const subscription = (await created.json()) as { id: string };

  await page.goto('/levels');
  await expect(page.getByText(/for Acme LLC, soonest first\./)).toBeVisible();
  const table = page.getByRole('region', { name: 'Deadlines' });
  await expect(table).toHaveAttribute('aria-busy', 'false');

  await page.getByRole('button', { name: 'Check Inventory and Lives now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText(/from Inventory and Lives/);
  await expect(table).toHaveAttribute('aria-busy', 'false');

  const coiRow = table.getByRole('row').filter({ hasText: `Renew ${coi}` });
  const lifeRow = table.getByRole('row').filter({ hasText: `${vendor} renews` });
  await expect(coiRow).toHaveCount(1);
  await expect(lifeRow).toHaveCount(1);
  await expect(coiRow.getByTestId('deadline-source')).toHaveText('from Inventory');
  await expect(coiRow).toContainText('Renewal');
  await expect(coiRow.getByTestId('days-left')).toHaveText('12 days left');
  await expect(coiRow.getByTestId('reminder')).toHaveText('14-day reminder');
  await expect(lifeRow.getByTestId('deadline-source')).toHaveText('from Lives');
  await expect(lifeRow.getByTestId('days-left')).toHaveText('3 days left');

  // Again: nothing new, and still one of each.
  await page.getByRole('button', { name: 'Check Inventory and Lives now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText('Nothing new from Inventory and Lives.');
  await expect(coiRow).toHaveCount(1);
  await expect(lifeRow).toHaveCount(1);

  // Plain words.
  await page.getByLabel('Arcade mode').uncheck();
  await expect(coiRow.getByTestId('deadline-source')).toHaveText('from Documents');
  await expect(lifeRow.getByTestId('deadline-source')).toHaveText('from Subscriptions');
  await expect(page.getByRole('button', { name: 'Check documents and subscriptions now' })).toBeVisible();
  await page.getByLabel('Arcade mode').check();

  // Done and deleted, they do not come back.
  await coiRow.getByRole('button', { name: `Done Renew ${coi}` }).click();
  await table.getByRole('button', { name: 'Yes, done' }).click();
  await expect(coiRow).toHaveCount(0);
  await lifeRow.getByRole('button', { name: `Delete ${vendor} renews` }).click();
  await table.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(lifeRow).toHaveCount(0);
  await page.getByRole('button', { name: 'Check Inventory and Lives now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText('Nothing new from Inventory and Lives.');
  await expect(coiRow).toHaveCount(0);
  await expect(lifeRow).toHaveCount(0);

  // Tidy Lives for the other tests.
  expect((await page.request.post(`/api/subscriptions/${subscription.id}/cancel`)).status()).toBe(200);
});
