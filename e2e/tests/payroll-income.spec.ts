import { expect, type APIRequestContext, type Page, test } from '@playwright/test';
import { setArcadeMode, startInArcadeMode } from './arcade-mode';
import { ACME, letters } from './matching';
import { overflows } from './tables';

// Payroll (#44): where each contract coin goes. Deposits matched to Acme's client contracts in Worlds reach Payroll as contract
// income, set against Acme's payroll cost (gross pay, employer taxes and fees) by month and for the year, with the income by
// contract and a labelled proportional share of payroll. Personal never sees Acme's figures. Everything here is in 2022, a year
// no other test uses, so the figures are exact. Made-up names and figures only.

startInArcadeMode();

const YEAR = 2022;
const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

interface Made {
  contractId: string;
  payments: { id: string; dueDate: string }[];
}

/** A client with one signed milestone contract for 2022. */
async function milestoneContract(request: APIRequestContext, clientName: string, title: string, milestones: { name: string; amountCents: number; dueDate: string }[]): Promise<Made> {
  const created = await request.post(`/api/clients?entityId=${ACME}`, { data: { name: clientName, payerNames: [], contactNotes: null } });
  expect(created.ok(), await created.text()).toBe(true);
  const client = (await created.json()) as { id: string };
  const drafted = await request.post(`/api/clients/${client.id}/contracts?entityId=${ACME}`, {
    data: { title, startDate: `${YEAR}-01-01`, endDate: `${YEAR}-12-31`, terms: { kind: 'Milestone', milestones } },
  });
  expect(drafted.ok(), await drafted.text()).toBe(true);
  const contract = (await drafted.json()) as { id: string };
  expect((await request.post(`/api/clients/contracts/${contract.id}/sign?entityId=${ACME}`, { data: { signedOn: `${YEAR}-01-01` } })).ok()).toBe(true);
  const payments = (await (await request.get(`/api/clients/expected-payments?entityId=${ACME}&contractId=${contract.id}`)).json()) as { id: string; dueDate: string }[];
  expect(payments).toHaveLength(milestones.length);
  return { contractId: contract.id, payments };
}

test('contract income is set against payroll by month and by contract, for one player only', async ({ page }) => {
  // Payroll learns of each match through Worlds' events, so the page is reloaded a few times until they are in.
  test.setTimeout(120_000);
  const stamp = Date.now();
  const tag = letters(stamp);
  const request = page.request;
  const build = await milestoneContract(request, `Sample Client ${tag}`, `Sample build ${tag}`, [
    { name: 'Design', amountCents: 300_000, dueDate: `${YEAR}-03-01` },
    { name: 'Launch', amountCents: 500_000, dueDate: `${YEAR}-05-02` },
  ]);
  const review = await milestoneContract(request, `Sample Client Two ${tag}`, `Sample review ${tag}`, [
    { name: 'Review', amountCents: 100_000, dueDate: `${YEAR}-03-15` },
  ]);

  // Three deposits, imported into the ledger; Worlds keeps its copy a moment later.
  const account = await request.post('/api/ledger/accounts', {
    data: { entityId: ACME, details: { name: `Income ${tag}`, kind: 'Checking', institution: 'Sample Bank', last4: String(stamp % 10_000).padStart(4, '0') } },
  });
  expect(account.ok()).toBe(true);
  const accountId = ((await account.json()) as { id: string }).id;
  const presets = (await (await request.get('/api/ledger/statement-presets')).json()) as { id: string; mapping: Record<string, unknown> }[];
  const csv = { ...presets.find((p) => p.id === 'signed-amount')!.mapping, dateFormat: 'yyyy-MM-dd' };
  const deposits = { design: `DEP DESIGN ${tag}`, launch: `DEP LAUNCH ${tag}`, review: `DEP REVIEW ${tag}` };
  const content = [
    'Date,Description,Amount',
    `${YEAR}-03-02,${deposits.design},3000.00`,
    `${YEAR}-05-03,${deposits.launch},5000.00`,
    `${YEAR}-03-16,${deposits.review},1000.00`,
  ].join('\n');
  const imported = await request.post(`/api/ledger/accounts/${accountId}/statements`, { data: { fileName: 'statement.csv', content, format: null, csv } });
  expect(imported.ok(), await imported.text()).toBe(true);

  let byDescription = new Map<string, string>();
  await expect(async () => {
    const list = (await (await request.get(`/api/clients/deposits?entityId=${ACME}`)).json()) as { transactionId: string; description: string }[];
    byDescription = new Map(list.map((d) => [d.description, d.transactionId]));
    expect(Object.values(deposits).every((d) => byDescription.has(d))).toBe(true);
  }).toPass({ timeout: 30_000 });

  const match = async (paymentId: string, description: string) => {
    const matched = await request.post(`/api/clients/expected-payments/${paymentId}/match?entityId=${ACME}`, {
      data: { transactionId: byDescription.get(description), partial: false },
    });
    expect(matched.ok(), await matched.text()).toBe(true);
  };
  await match(build.payments.find((p) => p.dueDate === `${YEAR}-03-01`)!.id, deposits.design);
  await match(build.payments.find((p) => p.dueDate === `${YEAR}-05-02`)!.id, deposits.launch);
  await match(review.payments[0].id, deposits.review);

  // Two pay runs: $2,000.00 gross, $153.00 employer taxes and $45.00 fees each, so $2,198.00 of payroll cost.
  for (const payDate of [`${YEAR}-03-15`, `${YEAR}-05-15`]) {
    const added = await request.post(`/api/payroll/pay-runs?entityId=${ACME}`, {
      data: {
        payDate, periodStart: `${payDate.slice(0, 8)}01`, periodEnd: payDate, employeeLabel: `Owner ${tag}`,
        grossCents: 200_000, employeeTaxesCents: 30_000, employerTaxesCents: 15_300, feesCents: 4_500, otherDeductionsCents: 0, netCents: 170_000,
      },
    });
    expect(added.ok(), await added.text()).toBe(true);
  }

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/payroll');
  await page.getByTestId('payroll-year').selectOption(String(YEAR));
  const region = page.getByRole('region', { name: `Contract income and payroll for ${YEAR}` });
  const contracts = region.getByTestId('income-contract-row');
  // Payroll learns of each match a moment after it is made: reload until all three are in.
  await expect(async () => {
    await page.reload();
    await page.getByTestId('payroll-year').selectOption(String(YEAR));
    await expect(region).toHaveAttribute('aria-busy', 'false');
    await expect(region.getByTestId('todate-income')).toHaveText('$9,000.00', { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });

  await expect(region.getByRole('heading', { level: 3 })).toHaveText(`Where the contract coins go in ${YEAR}`);
  await expect(region.getByTestId('income-intro')).toContainText('Figures for Acme LLC only, through Dec 31, 2022.');
  await expect(region.getByTestId('todate-cost')).toHaveText('$4,396.00');
  await expect(region.getByTestId('todate-left')).toHaveText('$4,604.00');

  const months = region.getByTestId('income-month-row');
  await expect(months).toHaveCount(13);
  const march = months.filter({ hasText: 'March' });
  await expect(march.getByTestId('income-month-income')).toHaveText('$4,000.00');
  await expect(march.getByTestId('income-month-cost')).toHaveText('$2,198.00');
  await expect(march.getByTestId('income-month-left')).toHaveText('$1,802.00');
  const may = months.filter({ hasText: 'May' });
  await expect(may.getByTestId('income-month-left')).toHaveText('$2,802.00');
  const year = months.filter({ hasText: `Year ${YEAR}` });
  await expect(year.getByTestId('income-month-income')).toHaveText('$9,000.00');
  await expect(year.getByTestId('income-month-cost')).toHaveText('$4,396.00');

  // By contract, largest first; the share of payroll is split by income and labelled as an illustration.
  await expect(contracts).toHaveCount(2);
  await expect(contracts.getByTestId('income-contract')).toHaveText([`Sample build ${tag}`, `Sample review ${tag}`]);
  await expect(contracts.getByTestId('income-client')).toHaveText([`Sample Client ${tag}`, `Sample Client Two ${tag}`]);
  await expect(contracts.getByTestId('income-contract-income')).toHaveText(['$8,000.00', '$1,000.00']);
  await expect(contracts.getByTestId('income-contract-share')).toHaveText(['$3,907.56', '$488.44']);
  await expect(contracts.getByTestId('income-contract-left')).toHaveText(['$4,092.44', '$511.56']);
  await expect(region.getByTestId('share-note')).toContainText('as an illustration only');
  expect(await overflows(page)).toEqual([]);

  // Unmatched in Worlds, the review's income comes off; matched again, it is back.
  const reviewDeposit = byDescription.get(deposits.review)!;
  expect((await request.delete(`/api/clients/payment-matches/${reviewDeposit}?entityId=${ACME}`)).ok()).toBe(true);
  await expect(async () => {
    await page.reload();
    await page.getByTestId('payroll-year').selectOption(String(YEAR));
    await expect(region).toHaveAttribute('aria-busy', 'false');
    await expect(region.getByTestId('todate-income')).toHaveText('$8,000.00', { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await expect(contracts).toHaveCount(1);
  await expect(contracts.getByTestId('income-contract-share')).toHaveText('$4,396.00');
  await match(review.payments[0].id, deposits.review);
  await expect(async () => {
    await page.reload();
    await page.getByTestId('payroll-year').selectOption(String(YEAR));
    await expect(region).toHaveAttribute('aria-busy', 'false');
    await expect(region.getByTestId('todate-income')).toHaveText('$9,000.00', { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });

  // Plain names with arcade mode off.
  await setArcadeMode(request, false);
  await page.reload();
  await page.getByTestId('payroll-year').selectOption(String(YEAR));
  await expect(region.getByRole('heading', { level: 3 })).toHaveText(`Contract income and payroll in ${YEAR}`);
  await expect(region.getByTestId('income-intro')).toContainText('deposits matched in Clients');
  await setArcadeMode(request, true);
  await page.reload();
  await page.getByTestId('payroll-year').selectOption(String(YEAR));
  await expect(region.getByRole('heading', { level: 3 })).toHaveText(`Where the contract coins go in ${YEAR}`);

  // Personal has none of Acme's: never combined.
  await switchPlayer(page, 'Personal');
  await page.getByTestId('payroll-year').selectOption(String(YEAR));
  const personal = page.getByRole('region', { name: `Contract income and payroll for ${YEAR}` });
  await expect(personal).toHaveAttribute('aria-busy', 'false');
  await expect(personal.getByTestId('income-intro')).toContainText('Figures for Personal only');
  await expect(personal.getByTestId('todate-income')).toHaveText('$0.00');
  await expect(personal.getByTestId('income-contract-row')).toHaveCount(0);
  await expect(personal).toContainText(`No contract income received in ${YEAR} to date.`);
});
