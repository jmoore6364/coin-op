import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight, isoDay } from './days';
import { ACME, firstOfMonthIso, letters } from './matching';
import { overflows } from './tables';

// Worlds (#41): a client's income received against expected (to date and over the term, per contract and for the client),
// overdue payments highlighted, the renewal calendar for the next 12 months, and Home's "Needs you this week" listing the
// overdue payments and the contract ending this week. The app counts days by its local clock, so the dates here are
// worked out from today the same way. Made-up names only.

startInArcadeMode();
clearOfMidnight();

const usd = (cents: number) => `$${(cents / 100).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
const local = (iso: string) => {
  const [y, m, d] = iso.split('-').map(Number);
  return new Date(y, m - 1, d);
};
const monthYear = (iso: string) => local(iso).toLocaleDateString('en-US', { month: 'long', year: 'numeric' });
const shortYear = (iso: string) => local(iso).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });
/** Whole local days from `iso` to today. */
const daysSince = (iso: string) => Math.round((local(isoDay()).getTime() - local(iso).getTime()) / 86_400_000);

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

interface Setup {
  clientName: string;
  retainer: string;
  project: string;
  end: string;
  launch: string;
}

/**
 * Acme LLC: a client with a $1,000 monthly retainer due on the 1st, from two months ago, ending in 5 days, and a milestone
 * project ($500 kickoff last month, $2,000 launch in 40 days). Its first retainer is paid by a deposit imported into the
 * ledger and matched by hand.
 */
async function setUp(request: APIRequestContext): Promise<Setup> {
  const stamp = Date.now();
  const tag = letters(stamp);
  const payer = `SAMPLE PAYER ${tag}`;
  const clientName = `Sample Client ${stamp}`;
  const retainer = `Progress retainer ${tag}`;
  const project = `Progress project ${tag}`;
  const start = firstOfMonthIso(-2);
  const end = isoDay(5);
  const launch = isoDay(40);

  const created = await request.post(`/api/clients?entityId=${ACME}`, { data: { name: clientName, payerNames: [payer], contactNotes: null } });
  expect(created.ok()).toBe(true);
  const client = (await created.json()) as { id: string };
  const contracts: { id: string }[] = [];
  for (const [title, endDate, terms] of [
    [retainer, end, { kind: 'Retainer', amountCents: 100_000, every: 'Monthly', dueDay: 1 }],
    [project, null, { kind: 'Milestone', milestones: [{ name: 'Kickoff', amountCents: 50_000, dueDate: firstOfMonthIso(-1) }, { name: 'Launch', amountCents: 200_000, dueDate: launch }] }],
  ] as const) {
    const drafted = await request.post(`/api/clients/${client.id}/contracts?entityId=${ACME}`, { data: { title, startDate: start, endDate, terms } });
    expect(drafted.ok(), await drafted.text()).toBe(true);
    const contract = (await drafted.json()) as { id: string };
    expect((await request.post(`/api/clients/contracts/${contract.id}/sign?entityId=${ACME}`, { data: { signedOn: start } })).ok()).toBe(true);
    contracts.push(contract);
  }

  const account = await request.post('/api/ledger/accounts', {
    data: { entityId: ACME, details: { name: `Progress ${stamp}`, kind: 'Checking', institution: 'Sample Bank', last4: String(stamp % 10_000).padStart(4, '0') } },
  });
  expect(account.ok()).toBe(true);
  const accountId = ((await account.json()) as { id: string }).id;
  const presets = (await (await request.get('/api/ledger/statement-presets')).json()) as { id: string; mapping: Record<string, unknown> }[];
  const csv = { ...presets.find((p) => p.id === 'signed-amount')!.mapping, dateFormat: 'yyyy-MM-dd' };
  const description = `ACH ${payer}`;
  const content = ['Date,Description,Amount', `${start},${description},1000.00`].join('\n');
  const imported = await request.post(`/api/ledger/accounts/${accountId}/statements`, { data: { fileName: 'statement.csv', content, format: null, csv } });
  expect(imported.ok(), await imported.text()).toBe(true);

  // The deposit reaches Worlds a moment after the import.
  let transactionId = '';
  await expect(async () => {
    const deposits = (await (await request.get(`/api/clients/deposits?entityId=${ACME}`)).json()) as { transactionId: string; description: string }[];
    transactionId = deposits.find((d) => d.description === description)?.transactionId ?? '';
    expect(transactionId).not.toBe('');
  }).toPass({ timeout: 30_000 });
  const payments = (await (await request.get(`/api/clients/expected-payments?entityId=${ACME}&contractId=${contracts[0].id}`)).json()) as { id: string; dueDate: string }[];
  const first = payments.find((p) => p.dueDate === start)!;
  const matched = await request.post(`/api/clients/expected-payments/${first.id}/match?entityId=${ACME}`, { data: { transactionId, partial: false } });
  expect(matched.ok(), await matched.text()).toBe(true);
  return { clientName, retainer, project, end, launch };
}

test('a client shows received against expected, overdue payments highlighted, and the renewal calendar', async ({ page }) => {
  const s = await setUp(page.request);
  const lastMonth = firstOfMonthIso(-1);
  const thisMonth = firstOfMonthIso(0);
  // The 1st of this month is overdue unless today is the 1st; next month's is in the term if the end reaches it.
  const thisMonthOverdue = new Date().getDate() > 1;
  const termMonths = 3 + (firstOfMonthIso(1) <= s.end ? 1 : 0);

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/worlds');
  await expect(page.getByRole('region', { name: 'Clients' })).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: `Open ${s.clientName}` }).click();

  const income = page.getByRole('region', { name: `Income of ${s.clientName}` });
  await expect(income).toHaveAttribute('aria-busy', 'false');
  // The client: three retainers and the kickoff due so far, one retainer received.
  await expect(income.getByRole('progressbar', { name: 'All contracts to date' })).toHaveAttribute('aria-valuetext', '$1,000.00 of $3,500.00 received');
  await expect(income.getByRole('progressbar', { name: 'All contracts to date' })).toHaveAttribute('aria-valuenow', '29');
  const overdueCount = (thisMonthOverdue ? 2 : 1) + 1;
  const overdueCents = (thisMonthOverdue ? 200_000 : 100_000) + 50_000;
  await expect(income.getByTestId('client-overdue')).toHaveText(`${overdueCount} overdue, ${usd(overdueCents)} still to come`);

  const retainer = income.getByRole('listitem', { name: s.retainer });
  await expect(retainer.getByRole('progressbar', { name: 'To date' })).toHaveAttribute('aria-valuetext', '$1,000.00 of $3,000.00 received');
  await expect(retainer.getByRole('progressbar', { name: `Term to ${shortYear(s.end)}` })).toHaveAttribute(
    'aria-valuetext',
    `$1,000.00 of ${usd(termMonths * 100_000)} received`,
  );
  const overdueLabels = [`Retainer for ${monthYear(lastMonth)}`, ...(thisMonthOverdue ? [`Retainer for ${monthYear(thisMonth)}`] : [])];
  await expect(retainer.getByTestId('overdue-label')).toHaveText(overdueLabels);
  await expect(retainer.getByTestId('overdue-days').first()).toHaveText(`${daysSince(lastMonth)} days overdue`);

  const project = income.getByRole('listitem', { name: s.project });
  await expect(project.getByRole('progressbar', { name: 'To date' })).toHaveAttribute('aria-valuetext', '$0.00 of $500.00 received');
  await expect(project.getByRole('progressbar', { name: 'Whole contract' })).toHaveAttribute('aria-valuetext', '$0.00 of $2,500.00 received');
  await expect(project.getByTestId('overdue-label')).toHaveText(['Kickoff']);

  // The expected payments table highlights the overdue ones too.
  await page.getByRole('button', { name: `Expected payments of ${s.retainer}` }).click();
  const payments = page.getByRole('region', { name: `Expected payments of ${s.retainer}` });
  await expect(payments).toHaveAttribute('aria-busy', 'false');
  const lastMonthRow = payments.getByTestId('payment-row').filter({ hasText: `Retainer for ${monthYear(lastMonth)}` });
  await expect(lastMonthRow.getByTestId('payment-status')).toHaveText('Overdue');
  await expect(lastMonthRow).toHaveClass(/bg-crit-bg/);
  await expect(payments.getByTestId('payment-row').first()).not.toHaveClass(/bg-crit-bg/); // the received one
  expect(await overflows(page)).toEqual([]);

  // Waiving last month's retainer takes it out of the figures.
  await lastMonthRow.getByRole('button', { name: `Waive Retainer for ${monthYear(lastMonth)}` }).click();
  await page.getByRole('form', { name: `Waive Retainer for ${monthYear(lastMonth)}` }).getByRole('button', { name: 'Yes, waive' }).click();
  await expect(retainer.getByRole('progressbar', { name: 'To date' })).toHaveAttribute('aria-valuetext', '$1,000.00 of $2,000.00 received');
  await expect(retainer.getByTestId('overdue-label')).toHaveText(overdueLabels.slice(1));

  // The renewal calendar: the retainer's end and the launch, by month, with the client.
  await page.getByRole('button', { name: 'RENEWAL CALENDAR' }).click();
  const calendar = page.getByRole('region', { name: 'Renewal calendar' });
  await expect(calendar).toHaveAttribute('aria-busy', 'false');
  const ends = calendar.getByRole('list', { name: monthYear(s.end) }).getByTestId('calendar-entry').filter({ hasText: s.clientName }).filter({ hasText: s.retainer });
  await expect(ends.getByTestId('calendar-kind')).toHaveText('Contract ends');
  await expect(ends.getByTestId('calendar-date')).toHaveText(shortYear(s.end));
  await expect(ends.getByTestId('calendar-when')).toHaveText('in 5 days');
  const launch = calendar.getByRole('list', { name: monthYear(s.launch) }).getByTestId('calendar-entry').filter({ hasText: s.project });
  await expect(launch.getByTestId('calendar-kind')).toHaveText('Milestone due');
  await expect(launch.getByTestId('calendar-label')).toHaveText('Launch');
  await expect(launch.getByTestId('calendar-amount')).toHaveText('$2,000.00');
  await expect(launch.getByTestId('calendar-when')).toHaveText('in 40 days');
  // The kickoff is overdue, not upcoming: it is on the client's figures, not the calendar.
  await expect(calendar.getByTestId('calendar-entry').filter({ hasText: s.project }).filter({ hasText: 'Kickoff' })).toHaveCount(0);

  // Another player's calendar has none of this client's dates.
  await switchPlayer(page, 'Personal');
  await expect(calendar).toHaveAttribute('aria-busy', 'false');
  await expect(calendar.getByTestId('calendar-entry').filter({ hasText: s.clientName })).toHaveCount(0);
});

test('home lists overdue expected payments and contracts ending this week, labelled with their player', async ({ page }) => {
  const s = await setUp(page.request);
  const lastMonth = `Retainer for ${monthYear(firstOfMonthIso(-1))}`;

  await page.goto('/home');
  await switchPlayer(page, 'Personal');
  const panel = page.getByRole('region', { name: 'Needs you this week' });
  await expect(panel).toHaveAttribute('aria-busy', 'false');
  const list = panel.getByRole('list', { name: 'Needs you this week' });

  const overdue = list.getByRole('listitem').filter({ hasText: `${s.clientName}: ${lastMonth}` });
  await expect(overdue.getByTestId('needs-you-player')).toHaveText('Acme LLC');
  await expect(overdue.getByTestId('needs-you-source')).toHaveText('Worlds');
  await expect(overdue.getByTestId('needs-you-status')).toHaveText(`${daysSince(firstOfMonthIso(-1))} days overdue`);
  await expect(overdue.getByTestId('needs-you-amount')).toHaveText('$1,000.00');
  const kickoff = list.getByRole('listitem').filter({ hasText: `${s.clientName}: Kickoff` });
  await expect(kickoff.getByTestId('needs-you-amount')).toHaveText('$500.00');

  const ending = list.getByRole('listitem').filter({ hasText: `${s.clientName}: ${s.retainer}` });
  await expect(ending.getByTestId('needs-you-player')).toHaveText('Acme LLC');
  await expect(ending.getByTestId('needs-you-status')).toHaveText('ends in 5 days');
  await expect(ending.getByTestId('needs-you-amount')).toHaveCount(0);
  // The paid retainer and the launch in 40 days are not there.
  await expect(list.getByRole('listitem').filter({ hasText: `${s.clientName}: Launch` })).toHaveCount(0);
  await expect(list.getByRole('listitem').filter({ hasText: `${s.clientName}: Retainer for ${monthYear(firstOfMonthIso(-2))}` })).toHaveCount(0);

  // Opening it selects its player.
  await overdue.getByRole('link', { name: `Open ${s.clientName}: ${lastMonth} for Acme LLC` }).click();
  await expect(page).toHaveURL(/\/worlds$/);
  await expect(switcher(page)).toContainText('Acme LLC');
  await expect(page.getByRole('button', { name: `Open ${s.clientName}` })).toBeVisible();
});
