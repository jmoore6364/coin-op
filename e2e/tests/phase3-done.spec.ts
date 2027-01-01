import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight, isoDay } from './days';
import { ACME, firstOfMonthIso, letters } from './matching';

// Phase 3 Done line (#45, epic #37): payments expected under each client contract match what the bank shows received.
// Acme LLC gets two clients: Sample Client (with the payer name its deposits carry) on a monthly retainer ending in 20 days,
// and Sample Client Two on a milestone contract. Both are signed, a bank CSV with their deposits (plus an unrelated deposit
// and a money-out) is imported into Coins, and the suggested matches are confirmed in Worlds. Then every payment due so far
// shows Received, the progress bars show received = expected, the unrelated deposit stays unmatched, the retainer's end
// becomes a Levels renewal, and one pay run shows on the where-the-money-goes view as contract income minus payroll.
//
// Made-up names and figures only. Every run uses its own clients, account and descriptions; the amounts end in odd cents so
// they never equal another test's expected payment. The payroll figures for this year are read before and after, so other
// tests' pay runs and income in the same year do not change the check.

startInArcadeMode();
clearOfMidnight();

const usd = (cents: number) =>
  `${cents < 0 ? '-' : ''}$${(Math.abs(cents) / 100).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
const dollars = (cents: number) => `${Math.floor(cents / 100)}.${String(cents % 100).padStart(2, '0')}`;
const local = (iso: string) => {
  const [y, m, d] = iso.split('-').map(Number);
  return new Date(y, m - 1, d);
};
const monthYear = (iso: string) => local(iso).toLocaleDateString('en-US', { month: 'long', year: 'numeric' });
const monthName = (iso: string) => local(iso).toLocaleDateString('en-US', { month: 'long' });
const shortYear = (iso: string) => local(iso).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

interface IncomeView {
  toDate: { incomeCents: number; payrollCostCents: number; leftCents: number };
  months: { month: string; incomeCents: number; payrollCostCents: number; leftCents: number }[];
}

async function incomeView(page: Page, year: number): Promise<IncomeView> {
  const response = await page.request.get(`/api/payroll/income?entityId=${ACME}&year=${year}`);
  expect(response.ok(), await response.text()).toBe(true);
  return (await response.json()) as IncomeView;
}

async function addClient(page: Page, name: string, payerNames: string): Promise<void> {
  await page.getByRole('button', { name: '+ NEW WORLD' }).click();
  const form = page.getByRole('form', { name: 'Add a client' });
  await form.getByLabel('Name', { exact: true }).fill(name);
  if (payerNames) await form.getByLabel('Payer names').fill(payerNames);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
}

async function sign(page: Page, detail: ReturnType<Page['getByRole']>, title: string, signedOn: string): Promise<void> {
  const contract = detail.getByRole('row').filter({ hasText: title });
  await contract.getByRole('button', { name: `Sign ${title}` }).click();
  const form = page.getByRole('form', { name: `Sign ${title}` });
  await form.getByLabel('Signed on').fill(signedOn);
  await form.getByRole('button', { name: 'Yes, sign' }).click();
  await expect(form).toBeHidden();
  await expect(contract.getByTestId('contract-status')).toHaveText('Active');
}

test('Phase 3 Done line: payments expected under each client contract match what the bank shows received', async ({ page }) => {
  test.setTimeout(240_000);
  const stamp = Date.now();
  const tag = letters(stamp);
  const clientOne = `Sample Client ${tag}`;
  const clientTwo = `Sample Client Two ${tag}`;
  const payer = `SAMPLE CLIENT ${tag} INC`;
  const retainer = `Done retainer ${tag}`;
  const project = `Done project ${tag}`;
  const account = `Phase3 Checking ${stamp}`;

  const start = firstOfMonthIso(0);
  const end = isoDay(20);
  const launchDue = isoDay(40);
  const year = Number(start.slice(0, 4));
  // Odd cents: no other test's expected payment has these amounts.
  const unit = (stamp % 9_000) * 10;
  const retainerCents = 100_000 + unit + 7;
  const kickoffCents = 200_000 + unit + 3;
  const launchCents = 300_000;
  const unrelatedCents = 50_000 + unit + 9;
  const deposits = {
    retainer: `ACH ${payer}`,
    kickoff: `WIRE IN ${tag} KICKOFF`,
    unrelated: `MOBILE DEPOSIT ${tag}`,
    moneyOut: `CARD PAYMENT ${tag}`,
  };
  const retainerLabel = `Retainer for ${monthYear(start)}`;

  // The payroll view for this year before anything here, to check what this test adds.
  const before = await incomeView(page, year);
  const beforeMonth = before.months.find((m) => m.month === start.slice(0, 7)) ?? { incomeCents: 0, payrollCostCents: 0, leftCents: 0 };

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');

  // --- Worlds: two clients, a retainer and a milestone contract, both signed. ---
  await page.goto('/worlds');
  const clients = page.getByRole('region', { name: 'Clients' });
  await expect(clients).toHaveAttribute('aria-busy', 'false');

  await addClient(page, clientOne, payer);
  await expect(clients.getByRole('row').filter({ hasText: clientOne }).getByTestId('client-payers')).toHaveText(payer);
  const detailOne = page.getByRole('region', { name: `Contracts of ${clientOne}` });
  await expect(detailOne).toHaveAttribute('aria-busy', 'false');
  await detailOne.getByRole('button', { name: '+ DRAFT CONTRACT' }).click();
  let draft = page.getByRole('form', { name: 'Draft a contract' });
  await draft.getByLabel('Title').fill(retainer);
  await draft.getByLabel('Starts').fill(start);
  await draft.getByLabel('Ends').fill(end);
  await draft.getByLabel('Bills by').selectOption('Retainer');
  await draft.getByLabel('Amount ($)').fill(dollars(retainerCents));
  await draft.getByLabel('Every').selectOption('Monthly');
  await draft.getByLabel('Due day of the month').fill('1');
  await draft.getByRole('button', { name: 'SAVE DRAFT' }).click();
  await expect(draft).toBeHidden();
  await sign(page, detailOne, retainer, start);

  await addClient(page, clientTwo, '');
  const detailTwo = page.getByRole('region', { name: `Contracts of ${clientTwo}` });
  await expect(detailTwo).toHaveAttribute('aria-busy', 'false');
  await detailTwo.getByRole('button', { name: '+ DRAFT CONTRACT' }).click();
  draft = page.getByRole('form', { name: 'Draft a contract' });
  await draft.getByLabel('Title').fill(project);
  await draft.getByLabel('Starts').fill(start);
  await draft.getByLabel('Bills by').selectOption('Milestone');
  await draft.getByLabel('Milestone 1 name').fill('Kickoff');
  await draft.getByLabel('Milestone 1 amount ($)').fill(dollars(kickoffCents));
  await draft.getByLabel('Milestone 1 due').fill(start);
  await draft.getByRole('button', { name: '+ Milestone' }).click();
  await draft.getByLabel('Milestone 2 name').fill('Launch');
  await draft.getByLabel('Milestone 2 amount ($)').fill(dollars(launchCents));
  await draft.getByLabel('Milestone 2 due').fill(launchDue);
  await draft.getByRole('button', { name: 'SAVE DRAFT' }).click();
  await expect(draft).toBeHidden();
  await sign(page, detailTwo, project, start);

  // --- Coins: the bank's CSV, with both payments, an unrelated deposit and a money-out. ---
  await page.goto('/coins');
  await expect(switcher(page)).toContainText('Acme LLC');
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const accountForm = page.getByRole('form', { name: 'Add an account' });
  await accountForm.getByLabel('Name').fill(account);
  await accountForm.getByLabel('Type').selectOption({ label: 'Checking' });
  await accountForm.getByLabel('Bank or card issuer').fill('Sample Bank');
  await accountForm.getByLabel('Last 4 digits').fill(String(stamp % 10_000).padStart(4, '0'));
  await accountForm.getByRole('button', { name: 'SAVE' }).click();
  await expect(accountForm).toBeHidden();

  const csv = [
    'Date,Description,Amount',
    `${start},${deposits.retainer},${dollars(retainerCents)}`,
    `${start},${deposits.kickoff},${dollars(kickoffCents)}`,
    `${start},${deposits.unrelated},${dollars(unrelatedCents)}`,
    `${start},${deposits.moneyOut},-84.13`,
  ].join('\n');
  await page.getByRole('button', { name: `Import a statement into ${account}` }).click();
  const importPanel = page.getByRole('region', { name: `Import a statement into ${account}` });
  await importPanel.getByLabel('Statement file').setInputFiles({ name: 'statement.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf-8') });
  await expect(importPanel.getByTestId('statement-format')).toHaveText('CSV');
  await importPanel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await importPanel.getByLabel('Date format').fill('yyyy-MM-dd');
  await importPanel.getByRole('button', { name: 'PREVIEW' }).click();
  await expect(importPanel.getByTestId('preview-new')).toHaveText('4');
  await importPanel.getByRole('button', { name: 'IMPORT 4 ROWS' }).click();
  await expect(importPanel.getByTestId('import-result')).toHaveText('Imported 4 rows, skipped 0 already imported.');
  await importPanel.getByRole('button', { name: 'Close import' }).click();

  // --- Worlds: the suggested matches, confirmed. ---
  await page.goto('/worlds');
  await expect(clients).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: 'MATCH PAYMENTS' }).click();
  const matching = page.getByRole('region', { name: 'Match payments' });
  const retainerSuggestion = matching.getByTestId('suggestion-row').filter({ hasText: clientOne }).filter({ hasText: retainerLabel });
  const kickoffSuggestion = matching.getByTestId('suggestion-row').filter({ hasText: clientTwo }).filter({ hasText: 'Kickoff' });

  // The deposits reach Worlds a moment after the import: reload until both suggestions are there.
  await expect(async () => {
    await matching.getByRole('button', { name: 'Reload suggested matches' }).click();
    await expect(matching).toHaveAttribute('aria-busy', 'false');
    await expect(retainerSuggestion).toHaveCount(1, { timeout: 1_000 });
    await expect(kickoffSuggestion).toHaveCount(1, { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await expect(retainerSuggestion.getByTestId('suggestion-deposit')).toHaveText(deposits.retainer);
  await expect(retainerSuggestion.getByTestId('suggestion-reason')).toContainText(['Exact amount', `Payer name "${payer}" in the description`, 'On the due date']);
  await expect(kickoffSuggestion.getByTestId('suggestion-deposit')).toHaveText(deposits.kickoff);
  await expect(kickoffSuggestion.getByTestId('suggestion-reason')).toContainText(['Exact amount', 'On the due date']);
  // The unrelated deposit is not suggested for anything; the money-out is not a deposit at all.
  await expect(matching.getByTestId('suggestion-deposit').filter({ hasText: deposits.unrelated })).toHaveCount(0);
  await expect(matching.getByTestId('suggestion-deposit').filter({ hasText: deposits.moneyOut })).toHaveCount(0);
  // The future launch milestone is not suggested either: no deposit pays it.
  await expect(matching.getByTestId('suggestion-row').filter({ hasText: clientTwo }).filter({ hasText: 'Launch' })).toHaveCount(0);

  await retainerSuggestion.getByRole('button', { name: `Confirm ${deposits.retainer} as ${retainerLabel}` }).click();
  await retainerSuggestion.getByRole('button', { name: 'Yes, confirm' }).click();
  await expect(matching.getByTestId('match-notice')).toHaveText(`Matched ${deposits.retainer} (${usd(retainerCents)}) to ${retainerLabel}.`);
  await kickoffSuggestion.getByRole('button', { name: `Confirm ${deposits.kickoff} as Kickoff` }).click();
  await kickoffSuggestion.getByRole('button', { name: 'Yes, confirm' }).click();
  await expect(matching.getByTestId('match-notice')).toHaveText(`Matched ${deposits.kickoff} (${usd(kickoffCents)}) to Kickoff.`);
  await expect(matching.getByTestId('suggestion-row').filter({ hasText: clientOne })).toHaveCount(0);
  await expect(matching.getByTestId('suggestion-row').filter({ hasText: clientTwo })).toHaveCount(0);

  // The unrelated deposit stays unmatched; the money-out never became a deposit.
  const unmatched = (await (await page.request.get(`/api/clients/deposits?entityId=${ACME}`)).json()) as { description: string; amountCents: number }[];
  expect(unmatched.filter((d) => d.description === deposits.unrelated).map((d) => d.amountCents)).toEqual([unrelatedCents]);
  expect(unmatched.filter((d) => d.description === deposits.retainer || d.description === deposits.kickoff)).toEqual([]);
  expect(unmatched.filter((d) => d.description === deposits.moneyOut)).toEqual([]);

  // --- The Done line: each contract's payments due so far are Received, and received = expected. ---
  await page.getByRole('button', { name: `Open ${clientOne}` }).click();
  const incomeOne = page.getByRole('region', { name: `Income of ${clientOne}` });
  await expect(incomeOne).toHaveAttribute('aria-busy', 'false');
  await expect(incomeOne.getByRole('progressbar', { name: 'All contracts to date' })).toHaveAttribute(
    'aria-valuetext',
    `${usd(retainerCents)} of ${usd(retainerCents)} received`,
  );
  await expect(incomeOne.getByRole('progressbar', { name: 'All contracts to date' })).toHaveAttribute('aria-valuenow', '100');
  const retainerProgress = incomeOne.getByRole('listitem', { name: retainer });
  await expect(retainerProgress.getByRole('progressbar', { name: 'To date' })).toHaveAttribute(
    'aria-valuetext',
    `${usd(retainerCents)} of ${usd(retainerCents)} received`,
  );
  await expect(retainerProgress.getByTestId('overdue-label')).toHaveCount(0);
  await expect(incomeOne.getByTestId('client-overdue')).toHaveCount(0);

  await page.getByRole('button', { name: `Expected payments of ${retainer}` }).click();
  const retainerPayments = page.getByRole('region', { name: `Expected payments of ${retainer}` });
  await expect(retainerPayments).toHaveAttribute('aria-busy', 'false');
  const thisMonth = retainerPayments.getByTestId('payment-row').filter({ hasText: retainerLabel });
  await expect(thisMonth.getByTestId('payment-status')).toHaveText('Received');
  await expect(thisMonth.getByTestId('payment-received')).toHaveText(`Received ${usd(retainerCents)} on ${shortYear(start)}`);
  await expect(thisMonth.getByTestId('payment-match')).toHaveText(`Paid: ${deposits.retainer}, ${usd(retainerCents)} on ${shortYear(start)}`);
  // Any later month in the term is still to come: nothing overdue, nothing else received.
  await expect(retainerPayments.getByTestId('payment-status').filter({ hasText: 'Overdue' })).toHaveCount(0);
  await expect(retainerPayments.getByTestId('payment-status').filter({ hasText: 'Received' })).toHaveCount(1);

  await page.getByRole('button', { name: `Open ${clientTwo}` }).click();
  const incomeTwo = page.getByRole('region', { name: `Income of ${clientTwo}` });
  await expect(incomeTwo).toHaveAttribute('aria-busy', 'false');
  await expect(incomeTwo.getByRole('progressbar', { name: 'All contracts to date' })).toHaveAttribute(
    'aria-valuetext',
    `${usd(kickoffCents)} of ${usd(kickoffCents)} received`,
  );
  const projectProgress = incomeTwo.getByRole('listitem', { name: project });
  await expect(projectProgress.getByRole('progressbar', { name: 'To date' })).toHaveAttribute(
    'aria-valuetext',
    `${usd(kickoffCents)} of ${usd(kickoffCents)} received`,
  );
  await expect(projectProgress.getByRole('progressbar', { name: 'Whole contract' })).toHaveAttribute(
    'aria-valuetext',
    `${usd(kickoffCents)} of ${usd(kickoffCents + launchCents)} received`,
  );
  await expect(projectProgress.getByTestId('overdue-label')).toHaveCount(0);

  await page.getByRole('button', { name: `Expected payments of ${project}` }).click();
  const projectPayments = page.getByRole('region', { name: `Expected payments of ${project}` });
  await expect(projectPayments).toHaveAttribute('aria-busy', 'false');
  const kickoff = projectPayments.getByTestId('payment-row').filter({ hasText: 'Kickoff' });
  await expect(kickoff.getByTestId('payment-status')).toHaveText('Received');
  await expect(kickoff.getByTestId('payment-match')).toHaveText(`Paid: ${deposits.kickoff}, ${usd(kickoffCents)} on ${shortYear(start)}`);
  // The launch is not due yet, so it is still expected.
  await expect(projectPayments.getByTestId('payment-row').filter({ hasText: 'Launch' }).getByTestId('payment-status')).toHaveText('Expected');

  // --- Levels: the retainer's end in 20 days is a renewal deadline, from Worlds. ---
  await page.goto('/levels');
  await expect(switcher(page)).toContainText('Acme LLC');
  const deadlines = page.getByRole('region', { name: 'Deadlines' });
  await expect(deadlines).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: 'Check Inventory, Lives and Worlds now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText(/from Inventory, Lives and Worlds/);
  await expect(deadlines).toHaveAttribute('aria-busy', 'false');
  const renewal = deadlines.getByRole('row').filter({ hasText: `Renew ${clientOne}: ${retainer}` });
  await expect(renewal).toHaveCount(1);
  await expect(renewal.getByTestId('deadline-source')).toHaveText('from Worlds');
  await expect(renewal).toContainText('Renewal');
  await expect(renewal.getByTestId('days-left')).toHaveText('20 days left');
  // The milestone contract has no end date, so no renewal.
  await expect(deadlines.getByRole('row').filter({ hasText: project })).toHaveCount(0);

  // --- Payroll: one pay run today, and the contract income minus payroll. ---
  await page.goto('/payroll');
  await expect(switcher(page)).toContainText('Acme LLC');
  await page.getByRole('button', { name: '+ ADD PAY RUN' }).click();
  const payRun = page.getByRole('form', { name: 'Add a pay run' });
  await payRun.getByLabel('Pay date').fill(isoDay());
  await payRun.getByLabel('Period start').fill(start);
  await payRun.getByLabel('Period end').fill(isoDay());
  await payRun.getByLabel('Employee').fill('Owner');
  await payRun.getByLabel('Gross pay').fill('3000');
  await payRun.getByLabel('Taxes withheld').fill('450');
  await payRun.getByLabel('Other deductions').fill('0');
  await payRun.getByLabel('Net pay').fill('2550');
  await payRun.getByLabel('Employer taxes').fill('229.50');
  await payRun.getByLabel('Fees').fill('45');
  await payRun.getByRole('button', { name: 'SAVE' }).click();
  await expect(payRun).toBeHidden();
  await expect(page.getByTestId('payroll-year')).toHaveValue(String(year));

  // $3,000.00 gross + $229.50 employer taxes + $45.00 fees.
  const payrollCents = 327_450;
  const incomeCents = retainerCents + kickoffCents;
  const expected = {
    income: before.toDate.incomeCents + incomeCents,
    cost: before.toDate.payrollCostCents + payrollCents,
  };
  const region = page.getByRole('region', { name: `Contract income and payroll for ${year}` });
  // Payroll learns of each match through Worlds' events: reload until both are in.
  await expect(async () => {
    await page.reload();
    await page.getByTestId('payroll-year').selectOption(String(year));
    await expect(region).toHaveAttribute('aria-busy', 'false');
    await expect(region.getByTestId('todate-income')).toHaveText(usd(expected.income), { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await expect(region.getByTestId('todate-cost')).toHaveText(usd(expected.cost));
  await expect(region.getByTestId('todate-left')).toHaveText(usd(expected.income - expected.cost));
  await expect(region.getByTestId('income-intro')).toContainText('Figures for Acme LLC only');

  const month = region.getByTestId('income-month-row').filter({ has: page.getByTestId('income-month').getByText(monthName(start), { exact: true }) });
  await expect(month.getByTestId('income-month-income')).toHaveText(usd(beforeMonth.incomeCents + incomeCents));
  await expect(month.getByTestId('income-month-cost')).toHaveText(usd(beforeMonth.payrollCostCents + payrollCents));
  await expect(month.getByTestId('income-month-left')).toHaveText(usd(beforeMonth.incomeCents + incomeCents - beforeMonth.payrollCostCents - payrollCents));

  // Each contract's income, by name.
  const lines = region.getByTestId('income-contract-row');
  await expect(lines.filter({ hasText: retainer }).getByTestId('income-contract-income')).toHaveText(usd(retainerCents));
  await expect(lines.filter({ hasText: retainer }).getByTestId('income-client')).toHaveText(clientOne);
  await expect(lines.filter({ hasText: project }).getByTestId('income-contract-income')).toHaveText(usd(kickoffCents));
  await expect(lines.filter({ hasText: project }).getByTestId('income-client')).toHaveText(clientTwo);

  // The API agrees: this test added exactly its income and its pay run.
  const after = await incomeView(page, year);
  expect(after.toDate.incomeCents - before.toDate.incomeCents).toBe(incomeCents);
  expect(after.toDate.payrollCostCents - before.toDate.payrollCostCents).toBe(payrollCents);
  expect(after.toDate.leftCents).toBe(after.toDate.incomeCents - after.toDate.payrollCostCents);

  // --- Tidy up: the renewal level is done, so later runs start as before; the clients and contracts stay. ---
  await page.goto('/levels');
  await expect(deadlines).toHaveAttribute('aria-busy', 'false');
  await renewal.getByRole('button', { name: `Done Renew ${clientOne}: ${retainer}` }).click();
  await deadlines.getByRole('button', { name: 'Yes, done' }).click();
  await expect(renewal).toHaveCount(0);
});
