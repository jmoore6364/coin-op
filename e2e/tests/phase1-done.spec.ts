import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, Page, test } from '@playwright/test';

// Phase 1 Done line (#23): a month of Personal spending, across a bank account and a credit card, is imported,
// categorized and matched to its receipts, and an unused subscription drains a life.
//
// Made-up sample data only (e2e/fixtures). Every run uses its own accounts, receipts and subscription, and a per-run
// tag in the descriptions, so it can run again and again against the same data. In the e2e AppHost the intake worker
// uses its sample reader, never the Claude API: receipts are checked and corrected by hand in the review queue.

const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');
const usd = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' });
const MONTH = 'August 2026';

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

/** Letters, not digits: imports mask long digit runs in descriptions (they may be account numbers). */
function letters(n: number): string {
  return String(n).replace(/\d/g, (d) => 'abcdefghij'[Number(d)]);
}

function isoDay(daysFromToday: number): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

/** A fixture statement with this run's tag in every description. */
function fixture(fileName: string, run: string) {
  const text = readFileSync(join(__dirname, '..', 'fixtures', fileName), 'utf-8').replaceAll('{RUN}', run);
  return { name: fileName, mimeType: 'text/plain', buffer: Buffer.from(text, 'utf-8') };
}

/** "-$1,200.00" to -120000. */
function toCents(text: string): number {
  const negative = text.trim().startsWith('-');
  const cents = Math.round(Number(text.replace(/[^0-9.]/g, '')) * 100);
  return negative ? -cents : cents;
}

async function switchPlayer(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Switch player (business or personal)' }).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText(name);
}

async function addAccount(page: Page, name: string, type: 'Checking' | 'Credit card', institution: string, last4: string): Promise<void> {
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Bank or card issuer').fill(institution);
  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
}

async function importStatement(page: Page, account: string, file: ReturnType<typeof fixture>, rows: number): Promise<void> {
  await page.getByRole('button', { name: `Import a statement into ${account}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${account}` });
  await panel.getByLabel('Statement file').setInputFiles(file);
  if (file.name.endsWith('.csv')) {
    await expect(panel.getByTestId('statement-format')).toHaveText('CSV');
    await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
    await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  } else {
    await expect(panel.getByTestId('statement-format')).toHaveText('OFX/QFX');
  }
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await expect(panel.getByTestId('preview-new')).toHaveText(String(rows));
  await panel.getByRole('button', { name: `IMPORT ${rows} ROWS` }).click();
  await expect(panel.getByTestId('import-result')).toHaveText(`Imported ${rows} rows, skipped 0 already imported.`);
  await panel.getByRole('button', { name: 'Close import' }).click();
}

async function closeAccount(page: Page, name: string): Promise<void> {
  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
}

function totalOf(page: Page, category: string) {
  return page
    .getByRole('table', { name: 'Category totals' })
    .getByRole('row')
    .filter({ has: page.getByRole('cell', { name: category, exact: true }) })
    .getByTestId('category-total');
}

/** A category's total on screen, or 0 when the month has none in it. */
async function centsOf(page: Page, category: string): Promise<number> {
  const cell = totalOf(page, category);
  return (await cell.count()) === 0 ? 0 : toCents((await cell.textContent()) ?? '');
}

async function showMonth(page: Page, accountLabel: string): Promise<void> {
  await page.getByRole('combobox', { name: 'Account', exact: true }).selectOption({ label: accountLabel });
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: MONTH });
  await expect(page.getByRole('region', { name: `Category totals for ${MONTH}` })).toBeVisible();
}

test('Phase 1 Done line: a month of Personal spending is imported, categorized and matched, and an unused subscription drains a life', async ({ page }) => {
  test.setTimeout(180_000);
  const stamp = Date.now();
  const run = letters(stamp);
  const checking = `E2E Phase1 Checking ${stamp}`;
  const card = `E2E Phase1 Card ${stamp}`;
  const checkingLast4 = randomLast4();
  const cardLast4 = randomLast4();
  const gym = `E2E Phase1 Gym ${stamp}`;
  const d = (merchant: string) => `${merchant} ${run}`;

  // --- Personal, on both pages that follow. ---
  await page.goto('/coins');
  await switchPlayer(page, 'Personal');

  // --- An unused subscription: last used 90 days ago, it has already lost a life. ---
  await page.goto('/lives');
  await expect(page.getByText('Every recurring charge for Personal.', { exact: true })).toBeVisible();
  const drainedCount = page.getByTestId('drained-count');
  // Read the count only once the list has loaded: before then it shows 0.
  await expect(page.getByRole('region', { name: 'Subscriptions' })).toHaveAttribute('aria-busy', 'false');
  await expect(drainedCount).toHaveText(/^\d+$/);
  const drainedBefore = Number(await drainedCount.textContent());
  await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
  const subForm = page.getByRole('form', { name: 'Add a subscription' });
  await subForm.getByLabel('Vendor').fill(gym);
  await subForm.getByLabel('Price (USD)').fill('40.00');
  await subForm.getByLabel('Billed').selectOption('Monthly');
  await subForm.getByLabel('Next bill').fill(isoDay(20));
  await subForm.getByLabel('Last used').fill(isoDay(-90));
  await subForm.getByRole('button', { name: 'SAVE' }).click();
  await expect(subForm).toBeHidden();
  const subRow = page.getByRole('region', { name: 'Subscriptions' }).getByRole('row').filter({ hasText: gym });
  await expect(subRow).toContainText(/DRAINED|unused 60\+ days/);
  await expect(drainedCount).toHaveText(String(drainedBefore + 1));

  // --- Import a month: a CSV from the bank and an OFX file from the card. ---
  await page.goto('/coins');
  await expect(page.getByRole('button', { name: 'Switch player (business or personal)' })).toContainText('Personal');
  await addAccount(page, checking, 'Checking', 'Sample Bank', checkingLast4);
  await addAccount(page, card, 'Credit card', 'Sample Card', cardLast4);
  await importStatement(page, checking, fixture('phase1-checking.csv', run), 5);
  await importStatement(page, card, fixture('phase1-card.ofx', run), 4);

  const list = page.getByRole('table', { name: 'Transactions' });
  const category = (merchant: string) => list.getByLabel(`Category for ${d(merchant)}`);

  // Across both accounts, before categorizing: Personal may already hold other runs' August, so measure from here.
  await showMonth(page, 'All accounts');
  const groceriesBefore = await centsOf(page, 'Groceries');

  // --- Categorize the bank account's month. Two grocery runs share a name: pick them by row. ---
  await showMonth(page, `${checking} •••• ${checkingLast4}`);
  await expect(list.getByRole('row')).toHaveCount(6);
  await expect(totalOf(page, 'Uncategorized')).toHaveText('$1,067.30');
  await category('Sample Payroll').selectOption('Income');
  await category('Sample Power Co').selectOption('Utilities');
  await category('Sample Landlord').selectOption('Housing');
  for (const select of await list.getByLabel(`Category for ${d('Sample Grocer')}`).all()) {
    await expect(select).toBeEnabled();
    await select.selectOption('Groceries');
  }
  await expect(totalOf(page, 'Income')).toHaveText('$2,500.00');
  await expect(totalOf(page, 'Groceries')).toHaveText('-$136.55');
  await expect(totalOf(page, 'Utilities')).toHaveText('-$96.15');
  await expect(totalOf(page, 'Housing')).toHaveText('-$1,200.00');
  await expect(totalOf(page, 'Uncategorized')).toHaveCount(0);
  await expect(page.getByTestId('month-in')).toHaveText('$2,500.00');
  await expect(page.getByTestId('month-out')).toHaveText('-$1,432.70');

  // --- The card's month; the gym charge is linked to the subscription it pays for. ---
  await showMonth(page, `${card} •••• ${cardLast4}`);
  await expect(list.getByRole('row')).toHaveCount(5);
  await category('Sample Diner').selectOption('Dining');
  await category('Sample Gym').selectOption('Health');
  await category('Sample Hardware').selectOption('Shopping');
  await category('Sample Grocer').selectOption('Groceries');
  await expect(totalOf(page, 'Dining')).toHaveText('-$38.40');
  await expect(totalOf(page, 'Health')).toHaveText('-$40.00');
  await expect(totalOf(page, 'Shopping')).toHaveText('-$63.10');
  await expect(totalOf(page, 'Groceries')).toHaveText('-$21.75');
  await expect(totalOf(page, 'Uncategorized')).toHaveCount(0);
  await expect(page.getByTestId('month-out')).toHaveText('-$163.25');

  await list.getByRole('button', { name: `Subscription for ${d('Sample Gym')}` }).click();
  const picker = page.getByRole('group', { name: `Subscription for ${d('Sample Gym')}` });
  await picker.getByLabel(/Subscription it pays for|Life it pays for/).selectOption({ label: gym });
  await picker.getByRole('button', { name: 'LINK' }).click();
  await expect(picker).toBeHidden();
  await expect(list.getByRole('row').filter({ hasText: d('Sample Gym') }).getByTestId('subscription-pill')).toHaveText(new RegExp(`: ${gym}$`));

  // --- The month across the bank and the card: groceries from both, and never another player's money. ---
  await showMonth(page, 'All accounts');
  await expect(totalOf(page, 'Groceries')).toHaveText(usd.format((groceriesBefore - 15_830) / 100));
  await expect(list.getByRole('row').filter({ hasText: run })).toHaveCount(9);
  await expect(totalOf(page, 'Software')).toHaveCount(0); // a business category

  // --- Receipts: upload three, check the figures by hand, and match each to its charge. ---
  const receipts = [
    { file: `Sample Grocer ${stamp}.png`, merchant: 'Sample Grocer', date: '2026-08-03', total: '84.20', charge: d('Sample Grocer'), days: 'same day' },
    { file: `Sample Diner ${stamp}.png`, merchant: 'Sample Diner', date: '2026-08-04', total: '38.40', charge: d('Sample Diner'), days: '1 day later' },
    { file: `unreadable Sample Hardware ${stamp}.png`, merchant: 'Sample Hardware', date: '2026-08-16', total: '63.10', charge: d('Sample Hardware'), days: '2 days later' },
  ];
  await page.goto('/receipts');
  await expect(page.getByText(/Receipt photos and PDFs for Personal\./)).toBeVisible();
  await expect(page.getByTestId('receipt-count')).toBeVisible();
  await page.getByLabel('Choose receipt files').setInputFiles(receipts.map((r) => ({ name: r.file, mimeType: 'image/png', buffer: PNG })));
  await expect(page.getByTestId('uploaded')).toHaveText('Uploaded 3 receipts');

  for (const r of receipts) {
    const review = page.getByRole('listitem', { name: `Review ${r.file}` });
    const unreadable = r.file.startsWith('unreadable');
    // The sample reader reads a made-up receipt, or leaves the unreadable one to be entered by hand.
    await expect(review.getByTestId('review-status')).toHaveText(unreadable ? 'enter by hand' : 'needs review', { timeout: 30_000 });
    await review.getByRole('button', { name: `${unreadable ? 'Enter' : 'Check'} ${r.file}` }).click();
    const form = review.getByRole('form', { name: `Figures for ${r.file}` });
    await form.getByLabel('Merchant').fill(r.merchant);
    await form.getByLabel('Date').fill(r.date);
    await form.getByLabel('Total').fill(r.total);
    await form.getByRole('button', { name: 'CONFIRM' }).click();
    await expect(review).toHaveCount(0);
  }

  for (const r of receipts) {
    const toMatch = page.getByRole('listitem', { name: `Match ${r.file}` });
    const suggestion = toMatch.getByTestId('suggestion-row').filter({ hasText: r.charge });
    // Only the same-amount charge is suggested: the other groceries are different amounts.
    await expect(suggestion).toHaveCount(1);
    await expect(suggestion.getByTestId('suggestion-days')).toHaveText(r.days);
    await expect(suggestion).toContainText(`-$${r.total}`);
    await toMatch.getByRole('button', { name: `Match ${r.file} to ${r.charge}` }).click();
    await expect(toMatch).toHaveCount(0);
    const receiptRow = page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: r.file });
    await expect(receiptRow.getByTestId('receipt-matched')).toHaveText('matched');
    await expect(receiptRow.getByTestId('receipt-charge')).toContainText(r.charge);
  }

  // August's charges still without a receipt: the matched ones are gone; rent needs none.
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: MONTH });
  const charges = page.getByRole('table', { name: 'Charges without a receipt' });
  const open = (merchant: string) => charges.getByRole('row').filter({ hasText: d(merchant) });
  await expect(open('Sample Landlord')).toHaveCount(1);
  await expect(open('Sample Grocer')).toHaveCount(2); // the two grocery runs without a receipt
  await expect(open('Sample Diner')).toHaveCount(0);
  await expect(open('Sample Hardware')).toHaveCount(0);
  await expect(open('Sample Payroll')).toHaveCount(0); // money in is not a charge
  await charges.getByRole('button', { name: `No receipt needed for ${d('Sample Landlord')}` }).click();
  await expect(open('Sample Landlord')).toHaveCount(0);

  // Still matched after a reload: the Documents module marked them.
  await expect(async () => {
    await page.reload();
    for (const r of receipts) {
      await expect(
        page.getByRole('region', { name: 'Receipts' }).getByRole('row').filter({ hasText: r.file }).getByTestId('receipt-matched'),
      ).toHaveText('matched', { timeout: 1_000 });
    }
  }).toPass({ timeout: 20_000 });

  // --- The gym is billed every month but unused: it still drains a life, with its last bill from the card. ---
  await expect(async () => {
    await page.goto('/lives');
    await expect(subRow.getByTestId('last-billed')).toHaveText('Aug 12, 2026', { timeout: 1_000 });
  }).toPass({ timeout: 20_000 });
  await expect(subRow).toContainText(/DRAINED|unused 60\+ days/);
  await expect(drainedCount).toHaveText(String(drainedBefore + 1));

  // --- Clean up: cancel the subscription and close both accounts (their history stays). ---
  await subRow.getByRole('button', { name: `Cancel ${gym}` }).click();
  await subRow.getByRole('button', { name: 'Yes, cancel' }).click();
  await expect(subRow).toHaveCount(0);
  await expect(drainedCount).toHaveText(String(drainedBefore));

  await page.goto('/coins');
  await closeAccount(page, checking);
  await closeAccount(page, card);
});
