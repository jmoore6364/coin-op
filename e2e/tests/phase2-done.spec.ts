import { readFile } from 'node:fs/promises';
import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { unzip } from './zip';
import { isoDay, clearOfMidnight } from './days';

// Phase 2 Done line (#36, epic #24): a client's vendor packet (W-9, good standing, formation, agreement) comes out of the
// vault in one click. Also: every document in it records that it went out, a personal ID document can never go in a
// packet, and a document that is about to expire becomes a Levels deadline that shows on Home this week.
//
// Made-up names and files only. Every run uses its own documents, packet and titles, so it can run again on the same data.
// "Check Inventory, Lives and Worlds now" on Levels runs the expiry sweep at once instead of waiting for the daily one.

const ACME = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';
const PERSONAL = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02';

/** A small, valid, made-up PDF; the label makes every file's bytes different. */
const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label}\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

/** Letters, not digits, so an ID document's title never looks like it holds a number. */
const letters = (n: number) => String(n).replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

async function upload(page: Page, doc: { type: string; title: string; file: Buffer; expiresOn?: string; holder?: string }): Promise<void> {
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: doc.type });
  await form.getByLabel('Title').fill(doc.title);
  if (doc.holder) await form.getByLabel('Holder (optional)').fill(doc.holder);
  await form.getByLabel('Expires on (optional)').fill(doc.expiresOn ?? '');
  await form.getByLabel('Choose a document file').setInputFiles({ name: 'document.pdf', mimeType: 'application/pdf', buffer: doc.file });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${doc.title}`);
}

/** A document's id, from the API's list for that player. */
async function documentId(page: Page, entityId: string, title: string): Promise<string> {
  const listed = await page.request.get(`/api/documents/vault?entityId=${entityId}`);
  expect(listed.ok()).toBe(true);
  const found = ((await listed.json()) as Array<{ id: string; title: string }>).find((d) => d.title === title);
  expect(found, `${title} is in the vault`).toBeDefined();
  return found!.id;
}

startInArcadeMode();
clearOfMidnight();

test('Phase 2 Done line: a vendor packet comes out of the vault in one click, and an expiring document becomes a level', async ({ page }) => {
  test.setTimeout(180_000);
  const stamp = Date.now();
  const docs = [
    { type: 'W-9', title: `Sample W-9 ${stamp}` },
    // Good standing runs out in 5 days: still fine to send, and it should surface on Levels and Home.
    { type: 'Good standing', title: `Sample good standing ${stamp}`, expiresOn: isoDay(5) },
    { type: 'Formation', title: `Sample formation ${stamp}` },
    { type: 'Agreement', title: `Sample agreement ${stamp}` },
  ].map((d) => ({ ...d, file: pdf(`${d.title} for Acme LLC`) }));
  const goodStanding = docs[1].title;
  const packetName = `Sample Client vendor packet ${stamp}`;
  const passport = `Owner passport ${letters(stamp)}`;

  const list = page.getByRole('region', { name: 'Documents' });
  const packets = page.getByRole('region', { name: 'Vendor packets' });

  // --- Personal: an ID document. It is kept, but never offered for a packet, and the API refuses it too. ---
  await page.goto('/inventory');
  await switchPlayer(page, 'Personal');
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await upload(page, { type: 'Passport', title: passport, holder: 'Owner', file: pdf('sample passport scan'), expiresOn: isoDay(2000) });
  await expect(list.getByRole('row', { name: passport, exact: true }).getByTestId('vault-id')).toHaveText('ID');

  await expect(packets).toHaveAttribute('aria-busy', 'false');
  await packets.getByRole('button', { name: 'New packet', exact: true }).click();
  const personalPicker = packets.getByRole('combobox', { name: 'Add a document to the packet' });
  await expect(personalPicker.locator('option', { hasText: passport })).toHaveCount(0);
  await expect(packets.getByTestId('packet-id-note')).toBeVisible();
  await packets.getByRole('button', { name: 'Cancel' }).click();

  const passportId = await documentId(page, PERSONAL, passport);
  const ownPacket = await page.request.post(`/api/documents/packets?entityId=${PERSONAL}`, {
    data: { name: `Refused packet ${stamp}`, recipientLabel: 'Sample Client', documentIds: [passportId] },
  });
  expect(ownPacket.status()).toBe(400);
  expect(JSON.stringify(await ownPacket.json())).toContain("ID documents can't go in a vendor packet.");

  // --- Acme LLC: the four documents a client asks for. ---
  await switchPlayer(page, 'Acme LLC');
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await expect(packets).toHaveAttribute('aria-busy', 'false');
  for (const d of docs) await upload(page, d);

  // Personal's ID document can't sneak into Acme's packet either.
  const acmeIds = await Promise.all(docs.map((d) => documentId(page, ACME, d.title)));
  const crossed = await page.request.post(`/api/documents/packets?entityId=${ACME}`, {
    data: { name: `Refused packet ${stamp}`, recipientLabel: 'Sample Client', documentIds: [...acmeIds, passportId] },
  });
  expect(crossed.status()).toBe(400);
  expect(JSON.stringify(await crossed.json())).toContain("Document 5 is not one of this player's documents.");

  // --- The template for Sample Client: the four, in order. Acme's picker never offers Personal's passport. ---
  await packets.getByRole('button', { name: 'New packet', exact: true }).click();
  const editor = packets.getByRole('form', { name: 'New packet' });
  await editor.getByLabel('Name').fill(packetName);
  await editor.getByLabel('Recipient (optional)').fill('Sample Client');
  const add = editor.getByRole('combobox', { name: 'Add a document to the packet' });
  await expect(add.locator('option', { hasText: passport })).toHaveCount(0);
  for (const d of docs) await add.selectOption({ label: `${d.title} (${d.type})` });
  await expect(editor.getByTestId('packet-chosen-title')).toHaveText(docs.map((d) => d.title));
  await editor.getByRole('button', { name: 'SAVE PACKET' }).click();
  await expect(editor).toHaveCount(0);

  const saved = packets.getByRole('listitem', { name: packetName, exact: true });
  await expect(saved.getByTestId('packet-recipient')).toHaveText('for Sample Client');
  await expect(saved.getByTestId('packet-document')).toHaveText(docs.map((d, i) => `${i + 1}. ${d.title}`));

  // --- The Done line: ONE click, and the ZIP holds the four files in order, byte for byte as uploaded. ---
  const [download, zipRequest] = await Promise.all([
    page.waitForEvent('download'),
    page.waitForRequest((r) => /\/api\/documents\/packets\/[^/]+\/zip\?/.test(r.url())),
    saved.getByRole('button', { name: `Get packet ${packetName}` }).click(),
  ]);
  // Getting the ZIP records the send, so only a deliberate POST does it.
  expect(zipRequest.method()).toBe('POST');
  expect(download.suggestedFilename()).toBe(`${packetName}.zip`);
  const files = unzip(await readFile(await download.path()));
  expect(files.map((f) => f.name)).toEqual(docs.map((d, i) => `0${i + 1} - ${d.title}.pdf`));
  files.forEach((f, i) => expect(f.data.equals(docs[i].file), `${f.name} has the uploaded bytes`).toBe(true));
  await expect(saved.getByTestId('packet-status')).toHaveText(`Packet downloaded: ${packetName}.zip.`);
  await expect(saved.getByTestId('packet-warning')).toHaveCount(0);

  // --- Every document's audit log says it was sent. ---
  for (const d of docs) {
    await list.getByRole('row', { name: d.title, exact: true }).getByRole('button', { name: `Details of ${d.title}` }).click();
    const details = list.getByRole('region', { name: `Details of ${d.title}` });
    await expect(details).toHaveAttribute('aria-busy', 'false');
    await expect(details.getByRole('list', { name: `Activity of ${d.title}` }).getByTestId('vault-audit-action')).toHaveText(['Sent', 'Uploaded']);
  }

  // --- Levels: the expiring good standing becomes a Renewal deadline (the sweep, run now). ---
  await page.goto('/levels');
  await expect(switcher(page)).toContainText('Acme LLC');
  const deadlines = page.getByRole('region', { name: 'Deadlines' });
  await expect(deadlines).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: 'Check Inventory, Lives and Worlds now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText(/from Inventory, Lives and Worlds/);
  await expect(deadlines).toHaveAttribute('aria-busy', 'false');
  const level = deadlines.getByRole('row').filter({ hasText: `Renew ${goodStanding}` });
  await expect(level).toHaveCount(1);
  await expect(level.getByTestId('deadline-source')).toHaveText('from Inventory');
  await expect(level).toContainText('Renewal');
  await expect(level.getByTestId('days-left')).toHaveText('5 days left');
  // The documents with no expiry make no level.
  await expect(deadlines.getByRole('row').filter({ hasText: docs[0].title })).toHaveCount(0);

  // --- Home: "Needs you this week" shows the level and the document, each labelled Acme LLC. ---
  await page.goto('/home');
  const panel = page.getByRole('region', { name: 'Needs you this week' });
  await expect(panel).toHaveAttribute('aria-busy', 'false');
  const week = panel.getByRole('list', { name: 'Needs you this week' });
  const levelItem = week.getByRole('listitem').filter({ hasText: `Renew ${goodStanding}` });
  await expect(levelItem.getByTestId('needs-you-source')).toHaveText('Levels');
  await expect(levelItem.getByTestId('needs-you-player')).toHaveText('Acme LLC');
  await expect(levelItem.getByTestId('needs-you-status')).toHaveText('5 days left');
  const docItem = week.getByRole('listitem').filter({ hasText: goodStanding }).filter({ hasNotText: 'Renew' });
  await expect(docItem.getByTestId('needs-you-source')).toHaveText('Inventory');
  await expect(docItem.getByTestId('needs-you-status')).toHaveText('expires in 5 days');
  // Never another player's passport (it expires years from now) and never a summed figure.
  await expect(week.getByRole('listitem').filter({ hasText: passport })).toHaveCount(0);

  // The level opens Levels with Acme LLC selected.
  await week.getByRole('link', { name: `Open Renew ${goodStanding} for Acme LLC` }).click();
  await expect(page).toHaveURL(/\/levels$/);
  await expect(switcher(page)).toContainText('Acme LLC');

  // --- Tidy up: the level is done, so later runs start as before; the documents and packet stay, like earlier tests. ---
  await expect(deadlines).toHaveAttribute('aria-busy', 'false');
  await level.getByRole('button', { name: `Done Renew ${goodStanding}` }).click();
  await deadlines.getByRole('button', { name: 'Yes, done' }).click();
  await expect(level).toHaveCount(0);
});
