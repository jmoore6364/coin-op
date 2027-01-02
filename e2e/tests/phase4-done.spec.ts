import { expect, test, type Locator, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight, isoDay } from './days';

// Phase 4 Done line (#54, epic #46): an uploaded contract, receipt or statement files itself: type, entity, dates and amounts
// filled in, and deadlines suggested. For Acme LLC a made-up contract, receipt and statement are uploaded to Inventory; the
// worker reads each one (in the e2e AppHost its sample reader: made-up fields, never the Claude API) and each waits in Loot
// (To review) under Acme LLC with its kind, dates and amounts. Confirmed as read, the contract is filed as a Contract and its
// notice and end dates become Levels renewals "from Inventory", and a DRAFT contract is started in Worlds with the terms read;
// the receipt and the statement are filed in Inventory with their date and amount, pointing to Tickets and Coins for the rest.
// A document marked as a personal ID is Skipped and never reaches the queue.
//
// Made-up names and files only. Only the titles are changed before confirming (a tag of letters, so each run finds its own
// rows); every other value is kept as it was read.

const ACME = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';
const PERSONAL = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02';

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label}\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

/** Letters only: digits in a title read back would be masked like any long number. */
const tag = () => Date.now().toString().replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);

const local = (iso: string) => {
  const [y, m, d] = iso.split('-').map(Number);
  return new Date(y, m - 1, d);
};
const iso = (d: Date) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
/** Months from today as .NET's DateOnly.AddMonths counts them: a day past the month's end becomes its last day. */
function monthsFromToday(months: number): string {
  const today = local(isoDay());
  const last = new Date(today.getFullYear(), today.getMonth() + months + 1, 0).getDate();
  return iso(new Date(today.getFullYear(), today.getMonth() + months, Math.min(today.getDate(), last)));
}
const addDays = (day: string, days: number) => {
  const d = local(day);
  d.setDate(d.getDate() + days);
  return iso(d);
};
const daysFromToday = (day: string) => Math.round((local(day).getTime() - local(isoDay()).getTime()) / 86_400_000);
const shortDay = (day: string) => local(day).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });
const monthYear = (day: string) => local(day).toLocaleDateString('en-US', { month: 'long', year: 'numeric' });

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

/** Uploads a file to the player's Inventory as the type given. */
async function upload(page: Page, type: string, title: string, fileName: string): Promise<void> {
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Choose a document file').setInputFiles({ name: fileName, mimeType: 'application/pdf', buffer: pdf(`Made-up ${title}`) });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);
}

/** What was read on a review card, as label → value. */
async function fieldsOn(card: Locator): Promise<Record<string, string>> {
  const labels = await card.getByTestId('review-field-label').allTextContents();
  const values = await card.getByTestId('review-field-value').allTextContents();
  return Object.fromEntries(labels.map((l, i) => [l.trim(), values[i].trim()]));
}

interface VaultDocument {
  id: string;
  entityId: string;
  type: string;
  title: string;
  documentDate: string | null;
  intakeStatus: string | null;
  intakeKind: string | null;
  intakeFields: { name: string; value: string }[];
}

async function vault(page: Page, entityId: string): Promise<VaultDocument[]> {
  const response = await page.request.get(`/api/documents/vault?entityId=${entityId}`);
  expect(response.ok(), await response.text()).toBe(true);
  return (await response.json()) as VaultDocument[];
}

startInArcadeMode();
clearOfMidnight();

test('Phase 4 Done line: an uploaded contract, receipt or statement files itself, with its deadlines suggested', async ({ page }) => {
  test.setTimeout(240_000);
  const t = tag();
  const scans = { contract: `Done contract scan ${t}`, receipt: `Done receipt scan ${t}`, statement: `Done statement scan ${t}` };
  const idTitle = `Owner passport ${t}`;

  // What the sample reader reads, counted from today like the reader does.
  const today = isoDay();
  const start = monthsFromToday(-1);
  const end = monthsFromToday(11);
  const notice = addDays(end, -30);
  const lastMonthEnd = addDays(`${today.slice(0, 7)}-01`, -1);
  const lastMonthStart = `${lastMonthEnd.slice(0, 7)}-01`;

  // --- Inventory: three made-up documents for Acme LLC, uploaded as Other: the reader says what they are. ---
  await page.goto('/inventory');
  await expect(switcher(page)).toContainText('Acme LLC');
  const list = page.getByRole('region', { name: 'Documents' });
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await upload(page, 'Other', scans.contract, 'sample-contract.pdf');
  await upload(page, 'Other', scans.receipt, 'sample-receipt.pdf');
  await upload(page, 'Other', scans.statement, 'sample-statement.pdf');
  for (const scan of Object.values(scans)) {
    await expect(list.getByRole('row', { name: scan, exact: true }).getByTestId('vault-intake')).toHaveText('Read - needs review', { timeout: 30_000 });
  }
  await expect(list.getByRole('row', { name: scans.contract, exact: true }).getByTestId('vault-intake-kind')).toHaveText('Looks like: Contract');
  await expect(list.getByRole('row', { name: scans.receipt, exact: true }).getByTestId('vault-intake-kind')).toHaveText('Looks like: Receipt');
  await expect(list.getByRole('row', { name: scans.statement, exact: true }).getByTestId('vault-intake-kind')).toHaveText('Looks like: Bank statement');

  // --- Loot: each waits for review under Acme LLC, with its kind, dates and amounts. ---
  await page.goto('/review');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('LOOT');
  await expect(page.getByText(/that were read on their own/)).toContainText('Documents of Acme LLC');
  const queue = page.getByRole('region', { name: 'Documents to review' });
  await expect(queue).toHaveAttribute('aria-busy', 'false');
  // Only Acme LLC's queue has them.
  const queued = async (entity: string) =>
    ((await (await page.request.get(`/api/documents/review?entityId=${entity}`)).json()) as { title: string }[]).map((i) => i.title).filter((x) => x.includes(t));
  expect((await queued(ACME)).sort()).toEqual(Object.values(scans).sort());
  expect(await queued(PERSONAL)).toEqual([]);

  const contractCard = page.getByRole('article', { name: `Review ${scans.contract}` });
  await expect(contractCard.getByTestId('review-kind')).toHaveText('Looks like: Contract');
  expect(await fieldsOn(contractCard)).toMatchObject({
    Client: 'Sample Client',
    Title: 'Sample consulting agreement',
    Starts: shortDay(start),
    Ends: shortDay(end),
    'Notice by': shortDay(notice),
    Billing: 'Retainer',
    Amount: '$2,500.00',
    Every: 'Monthly',
    'Due day': 'day 1',
  });
  const suggested = contractCard.getByTestId('review-suggestion');
  await expect(suggested).toHaveCount(2);
  await expect(suggested.nth(0)).toContainText(`${shortDay(notice)}Give notice: Sample consulting agreement`);
  await expect(suggested.nth(1)).toContainText(`${shortDay(end)}Contract ends: Sample consulting agreement`);

  const receiptCard = page.getByRole('article', { name: `Review ${scans.receipt}` });
  await expect(receiptCard.getByTestId('review-kind')).toHaveText('Looks like: Receipt');
  expect(await fieldsOn(receiptCard)).toMatchObject({ Merchant: 'Sample Coffee Co', Date: shortDay(today), Total: '$12.50', Currency: 'USD' });
  await expect(receiptCard.getByTestId('review-suggestion')).toHaveCount(0);

  const statementCard = page.getByRole('article', { name: `Review ${scans.statement}` });
  await expect(statementCard.getByTestId('review-kind')).toHaveText('Looks like: Bank statement');
  expect(await fieldsOn(statementCard)).toMatchObject({
    From: 'Sample Bank',
    'Period from': shortDay(lastMonthStart),
    'Period to': shortDay(lastMonthEnd),
    'Ending balance': '$8,831.25',
  });
  await expect(statementCard.getByTestId('review-note')).toHaveText('This looks like a bank statement. Import it under Coins to read its rows.');
  await expect(statementCard.getByTestId('review-suggestion')).toHaveCount(0);

  // --- Confirm the contract as read: filed, both renewals kept, and a draft started in Worlds. ---
  const contractTitle = `Sample consulting agreement ${t}`;
  const noticeTitle = `Give notice: Sample consulting agreement ${t}`;
  const endsTitle = `Contract ends: Sample consulting agreement ${t}`;
  await contractCard.getByRole('button', { name: `Review ${scans.contract}` }).click();
  let form = page.getByRole('form', { name: `Confirm ${scans.contract}` });
  // Filled in from what was read.
  await expect(form.getByRole('combobox', { name: 'Kind' })).toHaveValue('Contract');
  await expect(form.getByLabel('Title', { exact: true }).first()).toHaveValue('Sample consulting agreement');
  await expect(form.getByLabel('Date on the document (optional)')).toHaveValue(start);
  const deadlineRows = form.getByTestId('review-deadline');
  await expect(deadlineRows).toHaveCount(2);
  await expect(deadlineRows.nth(0).getByLabel('Due')).toHaveValue(notice);
  await expect(deadlineRows.nth(1).getByLabel('Due')).toHaveValue(end);
  await expect(deadlineRows.nth(0).getByRole('checkbox')).toBeChecked();
  await expect(deadlineRows.nth(1).getByRole('checkbox')).toBeChecked();
  const clientPick = form.getByRole('combobox', { name: 'Client', exact: true });
  // The client read is picked when Acme LLC has one of that name, else it is named as a new one.
  if ((await clientPick.inputValue()) === '') await expect(form.getByLabel("New client's name")).toHaveValue('Sample Client');
  else await expect(clientPick.locator('option:checked')).toHaveText('Sample Client');
  await expect(form.getByLabel('Contract title')).toHaveValue('Sample consulting agreement');
  await expect(form.getByLabel('Starts')).toHaveValue(start);
  await expect(form.getByLabel('Ends (optional)')).toHaveValue(end);
  await expect(form.getByLabel('Bills by')).toHaveValue('Retainer');
  await expect(form.getByLabel('Amount ($)')).toHaveValue('2500.00');
  await expect(form.getByLabel('Every')).toHaveValue('Monthly');
  await expect(form.getByLabel('Due day of the month')).toHaveValue('1');
  await expect(form.getByTestId('review-hint')).toContainText('It is not signed');
  // Only the titles change, so this run finds its own rows.
  await form.getByLabel('Title', { exact: true }).first().fill(contractTitle);
  await deadlineRows.nth(0).getByLabel('Title').fill(noticeTitle);
  await deadlineRows.nth(1).getByLabel('Title').fill(endsTitle);
  await form.getByLabel('Contract title').fill(contractTitle);
  await form.getByRole('button', { name: 'Confirm and file' }).click();
  await expect(page.getByTestId('review-done')).toHaveText(`Filed ${contractTitle}: 2 deadlines added to Levels, draft contract started in Worlds.`);
  await expect(contractCard).toHaveCount(0);

  // --- Confirm the receipt and the statement as read: filed in Inventory as documents only. ---
  const receiptTitle = `Receipt Sample Coffee Co ${t}`;
  await receiptCard.getByRole('button', { name: `Review ${scans.receipt}` }).click();
  form = page.getByRole('form', { name: `Confirm ${scans.receipt}` });
  await expect(form.getByRole('combobox', { name: 'Kind' })).toHaveValue('Receipt');
  await expect(form.getByLabel('Title', { exact: true })).toHaveValue('Receipt Sample Coffee Co');
  await expect(form.getByLabel('Date on the document (optional)')).toHaveValue(today);
  await expect(form.getByTestId('review-hint')).toHaveText('Filed here as a document only. To match it to a charge, upload it under Tickets.');
  await form.getByLabel('Title', { exact: true }).fill(receiptTitle);
  await form.getByRole('button', { name: 'Confirm and file' }).click();
  await expect(page.getByTestId('review-done')).toHaveText(`Filed ${receiptTitle}.`);
  await expect(receiptCard).toHaveCount(0);

  const statementTitle = `Statement Sample Bank ${monthYear(lastMonthEnd)} ${t}`;
  await statementCard.getByRole('button', { name: `Review ${scans.statement}` }).click();
  form = page.getByRole('form', { name: `Confirm ${scans.statement}` });
  await expect(form.getByRole('combobox', { name: 'Kind' })).toHaveValue('BankStatement');
  await expect(form.getByLabel('Title', { exact: true })).toHaveValue(`Statement Sample Bank ${monthYear(lastMonthEnd)}`);
  await expect(form.getByLabel('Date on the document (optional)')).toHaveValue(lastMonthEnd);
  await expect(form.getByTestId('review-hint')).toHaveText('Filed here as a document only. To import its rows, use statement import under Coins.');
  await form.getByLabel('Title', { exact: true }).fill(statementTitle);
  await form.getByRole('button', { name: 'Confirm and file' }).click();
  await expect(page.getByTestId('review-done')).toHaveText(`Filed ${statementTitle}.`);
  await expect(statementCard).toHaveCount(0);
  expect(await queued(ACME)).toEqual([]);

  // --- Inventory: the three records, filled in: type, player, date and amount. ---
  await page.goto('/inventory');
  await expect(list).toHaveAttribute('aria-busy', 'false');
  const contractRow = list.getByRole('row', { name: contractTitle, exact: true });
  await expect(contractRow.getByTestId('vault-type')).toHaveText('Contract');
  await expect(contractRow.getByTestId('vault-intake')).toHaveText('Filed');
  await expect(contractRow.getByTestId('vault-filed-summary')).toHaveText(`Dated ${shortDay(start)} · Amount $2,500.00`);
  const receiptRow = list.getByRole('row', { name: receiptTitle, exact: true });
  await expect(receiptRow.getByTestId('vault-type')).toHaveText('Other');
  await expect(receiptRow.getByTestId('vault-intake')).toHaveText('Filed');
  await expect(receiptRow.getByTestId('vault-filed-summary')).toHaveText(`Dated ${shortDay(today)} · Total $12.50`);
  const statementRow = list.getByRole('row', { name: statementTitle, exact: true });
  await expect(statementRow.getByTestId('vault-type')).toHaveText('Other');
  await expect(statementRow.getByTestId('vault-intake')).toHaveText('Filed');
  await expect(statementRow.getByTestId('vault-filed-summary')).toHaveText(`Dated ${shortDay(lastMonthEnd)} · Ending balance $8,831.25`);
  for (const scan of Object.values(scans)) await expect(list.getByRole('row', { name: scan, exact: true })).toHaveCount(0);

  const filed = (await vault(page, ACME)).filter((d) => d.title.includes(t));
  const byTitle = (title: string) => filed.find((d) => d.title === title)!;
  expect(filed.map((d) => [d.title, d.entityId, d.type, d.intakeStatus, d.intakeKind, d.documentDate]).sort()).toEqual(
    [
      [contractTitle, ACME, 'Contract', 'Filed', 'Contract', start],
      [receiptTitle, ACME, 'Other', 'Filed', 'Receipt', today],
      [statementTitle, ACME, 'Other', 'Filed', 'BankStatement', lastMonthEnd],
    ].sort(),
  );
  expect(byTitle(receiptTitle).intakeFields.find((f) => f.name === 'totalCents')?.value).toBe('1250');
  expect(byTitle(statementTitle).intakeFields.find((f) => f.name === 'closingBalanceCents')?.value).toBe('883125');
  expect(byTitle(contractTitle).intakeFields.find((f) => f.name === 'amountCents')?.value).toBe('250000');
  // Nothing of this run is under Personal.
  expect((await vault(page, PERSONAL)).filter((d) => d.title.includes(t))).toEqual([]);

  // --- Levels: the contract's notice and end dates, as renewals from Inventory; nothing from the receipt or statement. ---
  const contractId = byTitle(contractTitle).id;
  await expect
    .poll(
      async () =>
        ((await (await page.request.get(`/api/deadlines?entityId=${ACME}`)).json()) as { title: string; sourceModule: string | null; sourceId: string | null; dueDate: string }[])
          .filter((d) => d.title.includes(t))
          .sort((a, b) => a.dueDate.localeCompare(b.dueDate))
          .map((d) => [d.title, d.sourceModule, d.sourceId, d.dueDate]),
      { timeout: 15_000 },
    )
    .toEqual([
      [noticeTitle, 'Documents', contractId, notice],
      [endsTitle, 'Documents', contractId, end],
    ]);
  await page.goto('/levels');
  await expect(switcher(page)).toContainText('Acme LLC');
  const levels = page.getByRole('region', { name: 'Deadlines' });
  await expect(levels).toHaveAttribute('aria-busy', 'false');
  for (const [title, day] of [
    [noticeTitle, notice],
    [endsTitle, end],
  ]) {
    const row = levels.getByRole('row').filter({ hasText: title });
    await expect(row).toHaveCount(1);
    await expect(row.getByTestId('deadline-source')).toHaveText('from Inventory');
    await expect(row).toContainText('Renewal');
    await expect(row.getByTestId('days-left')).toHaveText(`${daysFromToday(day)} days left`);
  }

  // --- Worlds: a DRAFT contract under Sample Client with the dates and terms read; never signed. ---
  const clientsOf = async () => (await (await page.request.get(`/api/clients?entityId=${ACME}`)).json()) as { id: string; name: string }[];
  let clientId = '';
  await expect
    .poll(
      async () => {
        for (const c of (await clientsOf()).filter((x) => x.name === 'Sample Client')) {
          const contracts = (await (await page.request.get(`/api/clients/${c.id}/contracts?entityId=${ACME}`)).json()) as { title: string }[];
          if (contracts.some((k) => k.title === contractTitle)) {
            clientId = c.id;
            return true;
          }
        }
        return false;
      },
      { timeout: 15_000 },
    )
    .toBe(true);
  await page.goto('/worlds');
  const clients = page.getByRole('region', { name: 'Clients' });
  await expect(clients).toHaveAttribute('aria-busy', 'false');
  const sampleClients = clients.getByRole('button', { name: 'Open Sample Client', exact: true });
  // Should Acme LLC have more than one client of that name, open the one the draft went to.
  const index = (await clientsOf()).filter((x) => x.name === 'Sample Client').findIndex((c) => c.id === clientId);
  await sampleClients.nth(Math.max(index, 0)).click();
  const detail = page.getByRole('region', { name: 'Contracts of Sample Client' });
  await expect(detail).toHaveAttribute('aria-busy', 'false');
  const draft = detail.getByRole('row').filter({ hasText: contractTitle });
  await expect(draft.getByTestId('contract-status')).toHaveText('Draft');
  await expect(draft.getByTestId('contract-term')).toHaveText(`${shortDay(start)} – ${shortDay(end)}`);
  await expect(draft.getByTestId('contract-terms')).toHaveText('$2,500.00 monthly, due on day 1');

  // --- A personal ID: Skipped, never read and never in the queue, even named like a contract. ---
  await page.goto('/inventory');
  await switchPlayer(page, 'Personal');
  await expect(list).toHaveAttribute('aria-busy', 'false');
  const form2 = page.getByRole('form', { name: 'Upload a document' });
  await form2.getByLabel('Type').selectOption({ label: 'Passport' });
  await form2.getByLabel('Expires on (optional)').fill(monthsFromToday(60));
  await upload(page, 'Passport', idTitle, 'sample-contract.pdf');
  const idRow = list.getByRole('row', { name: idTitle, exact: true });
  await expect(idRow.getByTestId('vault-id')).toHaveText('ID');
  await expect(idRow.getByTestId('vault-intake')).toHaveText('Skipped (personal ID)');
  await expect(idRow.getByTestId('vault-intake-kind')).toHaveCount(0);
  await expect(idRow.getByRole('button', { name: `What was read from ${idTitle}` })).toHaveCount(0);
  // Long enough for the worker to have answered, were it ever sent: it stays Skipped with nothing read, and out of the queue.
  await page.waitForTimeout(3_000);
  const id = (await vault(page, PERSONAL)).find((d) => d.title === idTitle)!;
  expect([id.intakeStatus, id.intakeKind, id.intakeFields]).toEqual(['Skipped', null, []]);
  expect(await queued(PERSONAL)).toEqual([]);
  await page.goto('/review');
  await expect(switcher(page)).toContainText('Personal');
  await expect(queue).toHaveAttribute('aria-busy', 'false');
  await expect(page.getByRole('article', { name: `Review ${idTitle}` })).toHaveCount(0);

  // --- Tidy up: the renewal levels are done, so later runs start as before; the documents and the draft stay. ---
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/levels');
  await expect(levels).toHaveAttribute('aria-busy', 'false');
  for (const title of [noticeTitle, endsTitle]) {
    const row = levels.getByRole('row').filter({ hasText: title });
    await row.getByRole('button', { name: `Done ${title}` }).click();
    await levels.getByRole('button', { name: 'Yes, done' }).click();
    await expect(row).toHaveCount(0);
  }
});
