import { readFile } from 'node:fs/promises';
import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { unzip } from './zip';

// Inventory (#28): vendor packets. Save a packet of four documents in order, then get it in one click as a ZIP of their
// current versions. A deleted document is left out after a warning and an inline confirm. Made-up names and files only.

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label} for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

startInArcadeMode();

async function upload(page: Page, type: string, title: string, file: Buffer) {
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: `${title}.pdf`, mimeType: 'application/pdf', buffer: file });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);
}

test('save a vendor packet of four documents and get it in one click', async ({ page }) => {
  const stamp = Date.now();
  const docs = [
    { type: 'W-9', title: `Sample W-9 ${stamp}` },
    { type: 'Good standing', title: `Sample good standing ${stamp}` },
    { type: 'Formation', title: `Sample formation ${stamp}` },
    { type: 'Agreement', title: `Sample agreement ${stamp}` },
  ].map((d) => ({ ...d, file: pdf(d.title) }));
  const name = `Sample Client vendor packet ${stamp}`;

  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  const packets = page.getByRole('region', { name: 'Vendor packets' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await expect(packets).toHaveAttribute('aria-busy', 'false');
  for (const d of docs) await upload(page, d.type, d.title, d.file);

  // The template: a name, who it is for, and the four documents in order.
  await packets.getByRole('button', { name: 'New packet' }).click();
  const editor = packets.getByRole('form', { name: 'New packet' });
  await editor.getByLabel('Name').fill(name);
  await editor.getByLabel('Recipient (optional)').fill('Sample Client');
  const add = editor.getByRole('combobox', { name: 'Add a document to the packet' });
  for (const d of docs) await add.selectOption({ label: `${d.title} (${d.type})` });
  await expect(editor.getByTestId('packet-chosen-title')).toHaveText(docs.map((d) => d.title));
  await editor.getByRole('button', { name: 'SAVE PACKET' }).click();
  await expect(editor).toHaveCount(0);

  const saved = packets.getByRole('listitem', { name, exact: true });
  await expect(saved.getByTestId('packet-recipient')).toHaveText('for Sample Client');
  await expect(saved.getByTestId('packet-document')).toHaveText(docs.map((d, i) => `${i + 1}. ${d.title}`));

  // One click: the ZIP, the current version of each document, in order. Getting it records a send, so it is a POST.
  const [download, zipRequest] = await Promise.all([
    page.waitForEvent('download'),
    page.waitForRequest((r) => /\/api\/documents\/packets\/[^/]+\/zip\?/.test(r.url())),
    saved.getByRole('button', { name: `Get packet ${name}` }).click(),
  ]);
  expect(zipRequest.method()).toBe('POST');
  expect(download.suggestedFilename()).toBe(`${name}.zip`);
  const files = unzip(await readFile(await download.path()));
  expect(files.map((f) => f.name)).toEqual(docs.map((d, i) => `0${i + 1} - ${d.title}.pdf`));
  files.forEach((f, i) => expect(f.data.equals(docs[i].file)).toBe(true));
  await expect(saved.getByTestId('packet-status')).toHaveText(`Packet downloaded: ${name}.zip.`);

  // A plain GET of the same address (a prefetch, a link preview) is refused and records nothing.
  expect((await page.request.get(zipRequest.url())).status()).toBe(405);

  // Each document's activity says it went out, once.
  const w9 = docs[0].title;
  await list.getByRole('row', { name: w9, exact: true }).getByRole('button', { name: `Details of ${w9}` }).click();
  const details = list.getByRole('region', { name: `Details of ${w9}` });
  await expect(details).toHaveAttribute('aria-busy', 'false');
  await expect(details.getByRole('list', { name: `Activity of ${w9}` }).getByTestId('vault-audit-action')).toHaveText(['Sent', 'Uploaded']);

  // A deleted document is left out, but only after the warning and a confirm.
  const agreement = docs[3].title;
  const row = list.getByRole('row', { name: agreement, exact: true });
  await row.getByRole('button', { name: `Delete ${agreement}` }).click();
  await row.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(row).toHaveCount(0);
  await expect(saved.getByTestId('packet-document').nth(3)).toHaveText('4. A deleted document (left out)');

  await saved.getByRole('button', { name: `Get packet ${name}` }).click();
  await expect(saved.getByTestId('packet-warning')).toHaveText([`${agreement} (document 4) was deleted. It is left out.`]);
  const [again] = await Promise.all([page.waitForEvent('download'), saved.getByRole('button', { name: 'Yes, download it' }).click()]);
  expect(unzip(await readFile(await again.path())).map((f) => f.name)).toEqual(docs.slice(0, 3).map((d, i) => `0${i + 1} - ${d.title}.pdf`));

  // Another player has its own packets.
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(packets).toHaveAttribute('aria-busy', 'false');
  await expect(packets.getByRole('listitem', { name, exact: true })).toHaveCount(0);
});
