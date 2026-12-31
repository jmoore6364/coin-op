import { expect, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { overflows } from './tables';

// Worlds (#38): clients per player, and contracts as event streams: drafted, signed, new terms, renewed, ended. Made-up
// client names only. Dates are fixed, so the tests never depend on today.

startInArcadeMode();

test('a client’s contract goes from draft to signed, new terms, renewed and ended, with its history', async ({ page }) => {
  const name = `Sample Client ${Date.now()}`;
  const title = 'Monthly retainer';
  await page.goto('/worlds');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('WORLDS');
  await expect(page.getByText(/Clients and their contracts for Acme LLC\./)).toBeVisible();
  const clients = page.getByRole('region', { name: 'Clients' });
  await expect(clients).toHaveAttribute('aria-busy', 'false');

  // Add the client, with the names the bank shows on its deposits.
  await page.getByRole('button', { name: '+ NEW WORLD' }).click();
  const clientForm = page.getByRole('form', { name: 'Add a client' });
  await clientForm.getByRole('button', { name: 'SAVE' }).click();
  await expect(clientForm.getByRole('alert')).toHaveText('Fill in the name.');
  await clientForm.getByLabel('Name', { exact: true }).fill(name);
  await clientForm.getByLabel('Payer names').fill('SAMPLE CLIENT INC\nSMPL CLIENT');
  await clientForm.getByLabel('Contact notes').fill('Pays by ACH');
  await clientForm.getByRole('button', { name: 'SAVE' }).click();
  await expect(clientForm).toBeHidden();
  const row = clients.getByRole('row').filter({ hasText: name });
  await expect(row.getByTestId('client-payers')).toHaveText('SAMPLE CLIENT INC, SMPL CLIENT');
  await expect(row.getByTestId('client-contracts')).toHaveText('None open');

  // Adding it opens it. Draft a retainer.
  const detail = page.getByRole('region', { name: `Contracts of ${name}` });
  await expect(detail).toHaveAttribute('aria-busy', 'false');
  await expect(detail).toContainText('No contracts yet.');
  await detail.getByRole('button', { name: '+ DRAFT CONTRACT' }).click();
  const draft = page.getByRole('form', { name: 'Draft a contract' });
  await draft.getByLabel('Title').fill(title);
  await draft.getByLabel('Starts').fill('2027-01-01');
  await draft.getByLabel('Ends').fill('2027-12-31');
  await draft.getByLabel('Bills by').selectOption('Retainer');
  await draft.getByLabel('Amount ($)').fill('2500');
  await draft.getByLabel('Every').selectOption('Monthly');
  await draft.getByLabel('Due day of the month').fill('1');
  await draft.getByRole('button', { name: 'SAVE DRAFT' }).click();
  await expect(draft).toBeHidden();
  await expect(page.getByTestId('worlds-notice')).toHaveText(`Drafted ${title}.`);

  const contract = detail.getByRole('row').filter({ hasText: title });
  await expect(contract.getByTestId('contract-status')).toHaveText('Draft');
  await expect(contract.getByTestId('contract-term')).toHaveText('Jan 1, 2027 – Dec 31, 2027');
  await expect(contract.getByTestId('contract-terms')).toHaveText('$2,500.00 monthly, due on day 1');
  await expect(row.getByTestId('client-contracts')).toHaveText('1 draft');
  // A draft can't be renewed yet.
  await expect(contract.getByRole('button', { name: `Renew ${title}` })).toHaveCount(0);

  // Sign asks first; No calls it off.
  await contract.getByRole('button', { name: `Sign ${title}` }).click();
  const sign = page.getByRole('form', { name: `Sign ${title}` });
  await sign.getByRole('button', { name: 'No' }).click();
  await expect(sign).toBeHidden();
  await expect(contract.getByTestId('contract-status')).toHaveText('Draft');
  await contract.getByRole('button', { name: `Sign ${title}` }).click();
  await sign.getByLabel('Signed on').fill('2026-12-20');
  await sign.getByRole('button', { name: 'Yes, sign' }).click();
  await expect(sign).toBeHidden();
  await expect(contract.getByTestId('contract-status')).toHaveText('Active');
  await expect(contract).toContainText('signed Dec 20, 2026');
  await expect(row.getByTestId('client-contracts')).toHaveText('1 active');

  // New terms from July: hourly with expected hours, starting from the retainer in force.
  await contract.getByRole('button', { name: `New terms for ${title}` }).click();
  const rate = page.getByRole('form', { name: `New terms for ${title}` });
  await expect(rate.getByLabel('Amount ($)')).toHaveValue('2500.00');
  await rate.getByLabel('New terms from').fill('2027-07-01');
  await rate.getByLabel('Bills by').selectOption('Hourly');
  await rate.getByLabel('Rate per hour ($)').fill('150');
  await rate.getByLabel('Invoiced').selectOption('BiWeekly');
  await rate.getByLabel('Expected hours each period').fill('20');
  await rate.getByRole('button', { name: 'Yes, change terms' }).click();
  await expect(rate).toBeHidden();
  await expect(contract.getByTestId('contract-terms')).toHaveText('$150.00 an hour, invoiced every two weeks, about 20 hours (est. $3,000.00)');

  // Renew: a year on by default.
  await contract.getByRole('button', { name: `Renew ${title}` }).click();
  const renew = page.getByRole('form', { name: `Renew ${title}` });
  await expect(renew.getByLabel('New end date')).toHaveValue('2028-12-31');
  await renew.getByRole('button', { name: 'Yes, renew' }).click();
  await expect(renew).toBeHidden();
  await expect(contract.getByTestId('contract-term')).toHaveText('Jan 1, 2027 – Dec 31, 2028');

  // The contracts table fits the page too.
  expect(await overflows(page)).toEqual([]);

  // End it, with a reason.
  await contract.getByRole('button', { name: `End ${title}` }).click();
  const end = page.getByRole('form', { name: `End ${title}` });
  await end.getByLabel('Ended on').fill('2028-06-30');
  await end.getByRole('button', { name: 'Yes, end' }).click();
  await expect(end.getByRole('alert')).toHaveText('Say why it ended.');
  await end.getByLabel('Reason').fill('Project wrapped up');
  await end.getByRole('button', { name: 'Yes, end' }).click();
  await expect(end).toBeHidden();
  await expect(contract.getByTestId('contract-status')).toHaveText('Ended');
  await expect(contract).toContainText('ended Jun 30, 2028: Project wrapped up');
  await expect(contract.getByRole('button', { name: `New terms for ${title}` })).toHaveCount(0);
  await expect(contract.getByRole('button', { name: `End ${title}` })).toHaveCount(0);
  await expect(row.getByTestId('client-contracts')).toHaveText('None open');

  // The history, oldest first.
  await contract.getByRole('button', { name: `History of ${title}` }).click();
  const history = page.getByRole('list', { name: `History of ${title}` }).getByTestId('history-item');
  await expect(history).toHaveText([
    `Drafted "${title}", starting Jan 1, 2027: $2,500.00 monthly, due on day 1`,
    'Signed on Dec 20, 2026',
    'New terms from Jul 1, 2027: $150.00 an hour, invoiced every two weeks, about 20 hours (est. $3,000.00)',
    'Renewed to Dec 31, 2028',
    'Ended on Jun 30, 2028: Project wrapped up',
  ]);

  // A client with contracts keeps them: deleting it is refused.
  await row.getByRole('button', { name: `Delete ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(page.getByRole('alert')).toContainText('has contracts');
  await expect(row).toHaveCount(1);
});

test('clients belong to one player; milestones; plain names with arcade mode off', async ({ page }) => {
  const name = `Sample Client Two ${Date.now()}`;
  await page.goto('/worlds');
  await page.getByRole('button', { name: /Switch player/ }).click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(page.getByText(/Clients and their contracts for Personal\./)).toBeVisible();

  await page.getByRole('button', { name: '+ NEW WORLD' }).click();
  const clientForm = page.getByRole('form', { name: 'Add a client' });
  await clientForm.getByLabel('Name', { exact: true }).fill(name);
  await clientForm.getByRole('button', { name: 'SAVE' }).click();
  const detail = page.getByRole('region', { name: `Contracts of ${name}` });
  await detail.getByRole('button', { name: '+ DRAFT CONTRACT' }).click();
  const draft = page.getByRole('form', { name: 'Draft a contract' });
  await draft.getByLabel('Title').fill('Website build');
  await draft.getByLabel('Starts').fill('2027-02-01');
  await draft.getByLabel('Bills by').selectOption('Milestone');
  await draft.getByLabel('Milestone 1 name').fill('Design');
  await draft.getByLabel('Milestone 1 amount ($)').fill('2000');
  await draft.getByLabel('Milestone 1 due').fill('2027-03-01');
  await draft.getByRole('button', { name: '+ Milestone' }).click();
  await draft.getByLabel('Milestone 2 name').fill('Launch');
  await draft.getByLabel('Milestone 2 amount ($)').fill('4000');
  await draft.getByLabel('Milestone 2 due').fill('2027-06-01');
  await draft.getByRole('button', { name: 'SAVE DRAFT' }).click();
  const contract = detail.getByRole('row').filter({ hasText: 'Website build' });
  await expect(contract.getByTestId('contract-terms')).toHaveText('2 milestones: Design $2,000.00 Mar 1, 2027; Launch $4,000.00 Jun 1, 2027');
  await expect(contract.getByTestId('contract-term')).toHaveText('from Feb 1, 2027');

  // Not on the business's list.
  await page.getByRole('button', { name: /Switch player/ }).click();
  await page.getByRole('menuitemradio', { name: /Acme LLC/ }).click();
  await expect(page.getByText(/Clients and their contracts for Acme LLC\./)).toBeVisible();
  await expect(page.getByRole('region', { name: 'Clients' })).toHaveAttribute('aria-busy', 'false');
  await expect(page.getByRole('region', { name: 'Clients' }).getByRole('row').filter({ hasText: name })).toHaveCount(0);
  await expect(detail).toBeHidden();

  // Plain names.
  await page.getByLabel('Arcade mode').uncheck();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('CLIENTS');
  await expect(page.getByRole('button', { name: '+ ADD CLIENT' })).toBeVisible();
});
