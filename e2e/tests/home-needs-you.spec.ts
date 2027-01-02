import { expect, Page, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { isoDay, clearOfMidnight } from './days';

// Home (#34): "Needs you this week". Items due in the next 7 days or overdue, from every player, each labelled with its
// player, and each opening its page with that player selected. Made-up sample data only.

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label}\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

async function addDeadline(page: Page, title: string, due: string): Promise<void> {
  await page.getByRole('button', { name: /NEW LEVEL|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a deadline' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Kind').selectOption({ label: 'Task' });
  await form.getByLabel('Due').fill(due);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
}

async function deleteDeadline(page: Page, title: string): Promise<void> {
  const rows = page.getByRole('region', { name: 'Deadlines' }).getByRole('row').filter({ hasText: title });
  await rows.getByRole('button', { name: `Delete ${title}` }).click();
  await rows.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(rows).toHaveCount(0);
}

startInArcadeMode();
clearOfMidnight();

test('home lists what needs you this week from both players, each opening with its player selected', async ({ page }) => {
  // It sets up and cleans up items in four areas for two players: more than the default 30 seconds on a slow machine.
  test.setTimeout(60_000);
  const stamp = Date.now();
  const acmeLevel = `E2E Week task ${stamp}`;
  const acmeLater = `E2E Later task ${stamp}`;
  const personalLevel = `E2E Week overdue ${stamp}`;
  const personalDoc = `Sample permit ${stamp}`;
  const personalLife = `E2E Week Music ${stamp}`;

  // Acme LLC: one deadline this week, one next month.
  await page.goto('/levels');
  await switchPlayer(page, 'Acme LLC');
  await expect(page.getByRole('region', { name: 'Deadlines' })).toHaveAttribute('aria-busy', 'false');
  await addDeadline(page, acmeLevel, isoDay(2));
  await addDeadline(page, acmeLater, isoDay(30));

  // Personal: an overdue deadline, an expired document and a life renewing in 3 days.
  await switchPlayer(page, 'Personal');
  await expect(page.getByRole('region', { name: 'Deadlines' })).toHaveAttribute('aria-busy', 'false');
  await addDeadline(page, personalLevel, isoDay(-1));

  await page.goto('/inventory');
  await expect(switcher(page)).toContainText('Personal');
  const upload = page.getByRole('form', { name: 'Upload a document' });
  await upload.getByLabel('Type').selectOption({ label: 'License' });
  await upload.getByLabel('Title').fill(personalDoc);
  await upload.getByLabel('Expires on (optional)').fill(isoDay(-2));
  await upload.getByLabel('Choose a document file').setInputFiles({ name: 'permit.pdf', mimeType: 'application/pdf', buffer: pdf(personalDoc) });
  await upload.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${personalDoc}`);

  await page.goto('/lives');
  await expect(switcher(page)).toContainText('Personal');
  await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
  const life = page.getByRole('form', { name: 'Add a subscription' });
  await life.getByLabel('Vendor').fill(personalLife);
  await life.getByLabel('Price (USD)').fill('9.99');
  await life.getByLabel('Next bill').fill(isoDay(3));
  await life.getByLabel('Last used').fill(isoDay(0));
  await life.getByRole('button', { name: 'SAVE' }).click();
  await expect(life).toBeHidden();

  // Home, with Acme LLC selected: both players' items, each labelled with its player.
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/home');
  const panel = page.getByRole('region', { name: 'Needs you this week' });
  await expect(panel).toHaveAttribute('aria-busy', 'false');
  const list = panel.getByRole('list', { name: 'Needs you this week' });
  const item = (text: string) => list.getByRole('listitem').filter({ hasText: text });

  await expect(item(acmeLevel).getByTestId('needs-you-player')).toHaveText('Acme LLC');
  await expect(item(acmeLevel).getByTestId('needs-you-status')).toHaveText('2 days left');
  await expect(item(personalLevel).getByTestId('needs-you-player')).toHaveText('Personal');
  await expect(item(personalLevel).getByTestId('needs-you-status')).toHaveText('1 day overdue');
  await expect(item(personalDoc).getByTestId('needs-you-player')).toHaveText('Personal');
  await expect(item(personalDoc).getByTestId('needs-you-status')).toHaveText('expired');
  await expect(item(personalLife).getByTestId('needs-you-player')).toHaveText('Personal');
  await expect(item(personalLife).getByTestId('needs-you-status')).toHaveText('renews in 3 days');
  // A life shows its own price; nothing is added up across items or players.
  await expect(item(personalLife).getByTestId('needs-you-amount')).toHaveText('$9.99');
  await expect(item(acmeLater)).toHaveCount(0);
  await expect(panel.getByTestId('needs-you-error')).toHaveCount(0);

  // Overdue comes before due soon.
  const texts = await list.getByRole('listitem').allTextContents();
  expect(texts.findIndex((t) => t.includes(personalLevel))).toBeLessThan(texts.findIndex((t) => t.includes(acmeLevel)));

  // Plain labels for the area.
  await page.getByLabel('Arcade mode').uncheck();
  await expect(item(personalLife).getByTestId('needs-you-source')).toHaveText('Subscriptions');
  await expect(item(personalLevel).getByTestId('needs-you-source')).toHaveText('Deadlines');
  await page.getByLabel('Arcade mode').check();
  await expect(item(personalLife).getByTestId('needs-you-source')).toHaveText('Lives');

  // Opening Personal's item from Acme LLC's home switches to Personal.
  await list.getByRole('link', { name: `Open ${personalLevel} for Personal` }).click();
  await expect(page).toHaveURL(/\/levels$/);
  await expect(switcher(page)).toContainText('Personal');
  await expect(page.getByRole('region', { name: 'Deadlines' }).getByRole('row').filter({ hasText: personalLevel })).toHaveCount(1);

  // And Acme's item switches back.
  await page.goto('/home');
  await list.getByRole('link', { name: `Open ${acmeLevel} for Acme LLC` }).click();
  await expect(page).toHaveURL(/\/levels$/);
  await expect(switcher(page)).toContainText('Acme LLC');
  await expect(page.getByRole('region', { name: 'Deadlines' }).getByRole('row').filter({ hasText: acmeLevel })).toHaveCount(1);

  // Clean up the deadlines and the document, so later Levels and Inventory tests start as before.
  await expect(page.getByRole('region', { name: 'Deadlines' })).toHaveAttribute('aria-busy', 'false');
  await deleteDeadline(page, acmeLevel);
  await deleteDeadline(page, acmeLater);
  await switchPlayer(page, 'Personal');
  await expect(page.getByRole('region', { name: 'Deadlines' })).toHaveAttribute('aria-busy', 'false');
  await deleteDeadline(page, personalLevel);
  await page.goto('/inventory');
  const docs = page.getByRole('region', { name: 'Documents' });
  await expect(docs).toHaveAttribute('aria-busy', 'false');
  const docRow = docs.getByRole('row', { name: personalDoc, exact: true });
  await docRow.getByRole('button', { name: `Delete ${personalDoc}` }).click();
  await docRow.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(docs.getByRole('row', { name: personalDoc, exact: true })).toHaveCount(0);
});

/** Letters, not digits: imports mask long digit runs in descriptions (they may be account numbers). */
function letters(n: number): string {
  return String(n).replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);
}

test('home counts the charges waiting for a receipt per player and opens Receipts with that player', async ({ page }) => {
  const stamp = Date.now();
  const card = `E2E Waiting Card ${stamp}`;

  // Acme LLC: a card with two charges today and no receipts for them.
  await page.goto('/coins');
  await switchPlayer(page, 'Acme LLC');
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(card);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Bank or card issuer').fill('Sample Card');
  await form.getByLabel('Last 4 digits').fill(String(stamp % 10_000).padStart(4, '0'));
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
  await page.getByRole('button', { name: `Import a statement into ${card}` }).click();
  const importer = page.getByRole('region', { name: `Import a statement into ${card}` });
  const csv = ['Date,Description,Amount', `${isoDay(0)},Sample Lunch ${letters(stamp)},-12.50`, `${isoDay(0)},Sample Taxi ${letters(stamp)},-8.25`].join('\n');
  await importer.getByLabel('Statement file').setInputFiles({ name: 'statement.csv', mimeType: 'text/plain', buffer: Buffer.from(csv, 'utf-8') });
  await importer.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await importer.getByLabel('Date format').fill('yyyy-MM-dd');
  await importer.getByRole('button', { name: 'PREVIEW' }).click();
  await importer.getByRole('button', { name: 'IMPORT 2 ROWS' }).click();
  await expect(importer.getByTestId('import-result')).toHaveText('Imported 2 rows, skipped 0 already imported.');

  // What the ledger's to-do list says for each player: earlier tests may have left charges of their own this month.
  const me = await (await page.request.get('/api/me')).json();
  const waiting = async (name: string): Promise<number> => {
    const entity = me.entities.find((e: { name: string }) => e.name === name);
    const todo = await (await page.request.get(`/api/ledger/receipt-matches?entityId=${entity.id}`)).json();
    return todo.charges.filter((c: { noReceiptNeeded: boolean }) => !c.noReceiptNeeded).length;
  };
  const acme = await waiting('Acme LLC');
  expect(acme).toBeGreaterThanOrEqual(2);
  const personal = await waiting('Personal');

  await page.goto('/home');
  const panel = page.getByRole('region', { name: 'Needs you this week' });
  await expect(panel).toHaveAttribute('aria-busy', 'false');
  const list = panel.getByRole('list', { name: 'Needs you this week' });
  const waitingItem = (who: string) => list.getByRole('listitem').filter({ hasText: 'waiting for a receipt' }).filter({ has: page.getByTestId('needs-you-player').getByText(who, { exact: true }) });
  await expect(waitingItem('Acme LLC')).toContainText(`${acme} charges waiting for a receipt`);
  await expect(waitingItem('Acme LLC').getByTestId('needs-you-source')).toHaveText('Tickets');
  // A count only: no money figure on it.
  await expect(waitingItem('Acme LLC').getByTestId('needs-you-amount')).toHaveCount(0);
  await expect(waitingItem('Personal')).toHaveCount(personal > 0 ? 1 : 0);

  // It opens Receipts with Acme LLC selected, even from Personal.
  await switchPlayer(page, 'Personal');
  await list.getByRole('link', { name: `Open ${acme} charges waiting for a receipt for Acme LLC` }).click();
  await expect(page).toHaveURL(/\/receipts$/);
  await expect(switcher(page)).toContainText('Acme LLC');
  await expect(page.getByRole('table', { name: 'Charges without a receipt' }).getByRole('row').filter({ hasText: `Sample Lunch ${letters(stamp)}` })).toHaveCount(1);
});
