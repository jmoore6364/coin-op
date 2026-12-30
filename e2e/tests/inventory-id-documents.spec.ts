import { expect, request, test, type Page } from '@playwright/test';

// Inventory (#30): personal ID documents. Only the file, its title, an optional holder and the expiry date are kept, never the
// ID number. They can't be pinned or go in a packet, and a share link needs an explicit yes and lasts 24 hours. Made-up files
// and numbers only.

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label}\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

/** A unique tag made of letters only, so the title never looks like it holds an ID number. */
const tag = () => Date.now().toString().replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('an ID document keeps only the file and its expiry, and is shared only on a yes, for 24 hours', async ({ page }) => {
  const title = `Owner passport ${tag()}`;

  await page.goto('/inventory');
  await switchPlayer(page, 'Personal');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  // Picking an ID type shows the note and the holder field; nothing asks for a number.
  const form = page.getByRole('form', { name: 'Upload a document' });
  await expect(form.getByTestId('vault-id-note')).toHaveCount(0);
  await form.getByLabel('Type').selectOption({ label: 'Passport' });
  await expect(form.getByTestId('vault-id-note')).toContainText('only the file, its title, the holder and the expiry date are kept');
  await expect(form.getByLabel('Holder (optional)')).toBeVisible();
  await expect(form.getByLabel(/number/i)).toHaveCount(0);

  // A title that looks like it holds the number is refused.
  await form.getByLabel('Title').fill('Passport 123456789');
  await form.getByLabel('Holder (optional)').fill('Owner');
  await form.getByLabel('Expires on (optional)').fill('2031-05-31');
  await form.getByLabel('Choose a document file').setInputFiles({ name: 'scan.pdf', mimeType: 'application/pdf', buffer: pdf('sample passport scan') });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(form.getByRole('alert')).toHaveText('Leave the ID number out of the title. Coin-Op keeps only the file and its expiry date, never the number.');

  // The API says so too, even past the page.
  const refused = await page.request.post(`/api/documents/vault?entityId=0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02`, {
    multipart: { type: 'DriversLicense', title: 'License D1234567', file: { name: 'scan.pdf', mimeType: 'application/pdf', buffer: pdf('refused') } },
  });
  expect(refused.status()).toBe(400);

  await form.getByLabel('Title').fill(title);
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);

  const row = list.getByRole('row', { name: title, exact: true });
  await expect(row.getByTestId('vault-id')).toHaveText('ID');
  await expect(row.getByTestId('vault-holder')).toHaveText('Holder: Owner');
  await expect(row.getByTestId('vault-type')).toHaveText('Passport');
  // Never a power-up.
  await expect(row.getByRole('button', { name: `Pin ${title}` })).toHaveCount(0);

  // The API's answer has no field for a number.
  const listed = await page.request.get(`/api/documents/vault?entityId=0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02`);
  const passport = ((await listed.json()) as Array<Record<string, unknown>>).find((d) => d['title'] === title)!;
  expect(passport['isIdDocument']).toBe(true);
  expect(passport['holderLabel']).toBe('Owner');
  expect(Object.keys(passport).filter((k) => /number/i.test(k))).toEqual([]);
  const pinned = await page.request.put(`/api/documents/vault/${passport['id']}/power-up?entityId=0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02`, { data: {} });
  expect(pinned.status()).toBe(409);

  // Not offered for a vendor packet.
  const packets = page.getByRole('region', { name: 'Vendor packets' });
  await expect(packets).toHaveAttribute('aria-busy', 'false');
  await packets.getByRole('button', { name: 'New packet', exact: true }).click();
  const picker = packets.getByRole('combobox', { name: 'Add a document to the packet' });
  await expect(picker.locator('option')).not.toHaveCount(0);
  await expect(picker.locator('option', { hasText: title })).toHaveCount(0);
  await expect(packets.getByTestId('packet-id-note')).toBeVisible();
  await packets.getByRole('button', { name: 'Cancel' }).click();

  // Sharing: no lifetime to pick, and nothing goes out until "Yes, share this ID" is ticked.
  await row.getByRole('button', { name: `Details of ${title}` }).click();
  const details = list.getByRole('region', { name: `Details of ${title}` });
  await expect(details).toHaveAttribute('aria-busy', 'false');
  const share = details.getByRole('form', { name: `Share ${title}` });
  await expect(share.getByLabel('Lasts (days)')).toHaveCount(0);
  await share.getByRole('button', { name: 'CREATE LINK' }).click();
  await expect(details.getByRole('alert')).toContainText('Yes, share this ID');
  await expect(details.getByTestId('vault-link-url')).toHaveCount(0);

  await share.getByTestId('vault-share-id-confirm').check();
  await share.getByRole('button', { name: 'CREATE LINK' }).click();
  const url = await details.getByTestId('vault-link-url').inputValue();
  expect(url).toMatch(/\/api\/documents\/shared\/[A-Za-z0-9_-]{43}$/);
  await expect(details.getByRole('list', { name: `Share links of ${title}` }).getByTestId('vault-link-state')).toHaveText('active');

  const stranger = await request.newContext();
  const opened = await stranger.get(url);
  expect(opened.status()).toBe(200);
  await stranger.dispose();

  // The link runs out 24 hours after it was made.
  const links = await page.request.get(`/api/documents/vault/${passport['id']}/links?entityId=0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02`);
  const [made] = (await links.json()) as Array<{ createdAt: string; expiresAt: string }>;
  expect(Date.parse(made.expiresAt) - Date.parse(made.createdAt)).toBe(24 * 60 * 60 * 1000);
});
