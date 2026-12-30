import { expect, Page, test } from '@playwright/test';

// Home (#34): "Needs you this week". Items due in the next 7 days or overdue, from every player, each labelled with its
// player, and each opening its page with that player selected. Made-up sample data only.

function isoDay(daysFromToday: number): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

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

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('home lists what needs you this week from both players, each opening with its player selected', async ({ page }) => {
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
