import { expect, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight } from './days';
import { overflows } from './tables';

// Worlds (#39): signing a contract makes its expected payments from the terms, up to three months ahead; new terms change
// the ones not settled; one can be waived or given its invoiced amount. The app counts days by its local clock, so the dates
// here are worked out from today the same way. Made-up client names only.

startInArcadeMode();
clearOfMidnight();

/** The first of the month, `months` from this one, by the local calendar. */
function firstOfMonth(months: number): Date {
  const now = new Date();
  return new Date(now.getFullYear(), now.getMonth() + months, 1);
}

const iso = (d: Date) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
const monthYear = (d: Date) => d.toLocaleDateString('en-US', { month: 'long', year: 'numeric' });
const short = (d: Date) => d.toLocaleDateString('en-US', { month: 'short', day: 'numeric' });
const shortYear = (d: Date) => d.toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });

test('signing a retainer makes its expected payments; waive one, new terms, set an invoiced amount', async ({ page }) => {
  const name = `Sample Client ${Date.now()}`;
  const title = 'Retainer with payments';
  const start = firstOfMonth(-2);
  await page.goto('/worlds');
  const clients = page.getByRole('region', { name: 'Clients' });
  await expect(clients).toHaveAttribute('aria-busy', 'false');

  await page.getByRole('button', { name: '+ NEW WORLD' }).click();
  const clientForm = page.getByRole('form', { name: 'Add a client' });
  await clientForm.getByLabel('Name', { exact: true }).fill(name);
  await clientForm.getByRole('button', { name: 'SAVE' }).click();
  await expect(clientForm).toBeHidden();

  const detail = page.getByRole('region', { name: `Contracts of ${name}` });
  await detail.getByRole('button', { name: '+ DRAFT CONTRACT' }).click();
  const draft = page.getByRole('form', { name: 'Draft a contract' });
  await draft.getByLabel('Title').fill(title);
  await draft.getByLabel('Starts').fill(iso(start));
  await draft.getByLabel('Bills by').selectOption('Retainer');
  await draft.getByLabel('Amount ($)').fill('2000');
  await draft.getByLabel('Every').selectOption('Monthly');
  await draft.getByLabel('Due day of the month').fill('1');
  await draft.getByRole('button', { name: 'SAVE DRAFT' }).click();
  await expect(draft).toBeHidden();

  // A draft expects nothing yet.
  const contract = detail.getByRole('row').filter({ hasText: title });
  await expect(contract.getByRole('button', { name: `Expected payments of ${title}` })).toHaveCount(0);

  await contract.getByRole('button', { name: `Sign ${title}` }).click();
  const sign = page.getByRole('form', { name: `Sign ${title}` });
  await sign.getByLabel('Signed on').fill(iso(start));
  await sign.getByRole('button', { name: 'Yes, sign' }).click();
  await expect(sign).toBeHidden();
  await expect(contract.getByTestId('contract-status')).toHaveText('Active');

  // Every month since the start, and three months ahead.
  await contract.getByRole('button', { name: `Expected payments of ${title}` }).click();
  const payments = page.getByRole('region', { name: `Expected payments of ${title}` });
  await expect(payments).toHaveAttribute('aria-busy', 'false');
  const months = [-2, -1, 0, 1, 2, 3].map(firstOfMonth);
  await expect(payments.getByTestId('payment-label')).toHaveText(months.map((m) => `Retainer for ${monthYear(m)}`));
  await expect(payments.getByTestId('payment-due')).toHaveText(months.map(shortYear));
  await expect(payments.getByTestId('payment-amount')).toHaveText(months.map(() => '$2,000.00'));
  const status = payments.getByTestId('payment-status');
  await expect(status.nth(0)).toHaveText('Overdue');
  await expect(status.nth(1)).toHaveText('Overdue');
  await expect(status.nth(5)).toHaveText('Expected');
  expect(await overflows(page)).toEqual([]);

  // Waive the oldest: it asks first, and No calls it off.
  const oldest = `Retainer for ${monthYear(months[0])}`;
  await payments.getByRole('button', { name: `Waive ${oldest}` }).click();
  const waive = page.getByRole('form', { name: `Waive ${oldest}` });
  await waive.getByRole('button', { name: 'No' }).click();
  await expect(waive).toBeHidden();
  await expect(status.nth(0)).toHaveText('Overdue');
  await payments.getByRole('button', { name: `Waive ${oldest}` }).click();
  await waive.getByRole('button', { name: 'Yes, waive' }).click();
  await expect(waive).toBeHidden();
  await expect(page.getByTestId('worlds-notice')).toHaveText(`Waived ${oldest}.`);
  await expect(status.nth(0)).toHaveText('Waived');
  await expect(payments.getByRole('button', { name: `Waive ${oldest}` })).toHaveCount(0);

  // The status filter.
  await payments.getByLabel('Status').selectOption('Waived');
  await expect(payments.getByTestId('payment-label')).toHaveText([oldest]);
  await payments.getByLabel('Status').selectOption('');
  await expect(payments.getByTestId('payment-label')).toHaveCount(6);

  // New terms from next month: hourly with expected hours. The retainers from then on give way to estimates.
  const next = months[3];
  await contract.getByRole('button', { name: `New terms for ${title}` }).click();
  const rate = page.getByRole('form', { name: `New terms for ${title}` });
  await rate.getByLabel('New terms from').fill(iso(next));
  await rate.getByLabel('Bills by').selectOption('Hourly');
  await rate.getByLabel('Rate per hour ($)').fill('100');
  await rate.getByLabel('Invoiced').selectOption('Monthly');
  await rate.getByLabel('Expected hours each period').fill('10');
  await rate.getByRole('button', { name: 'Yes, change terms' }).click();
  await expect(rate).toBeHidden();

  const nextEnd = new Date(next.getFullYear(), next.getMonth() + 1, 0);
  const hours = `Hours ${short(next)} – ${shortYear(nextEnd)}`;
  const hoursRow = payments.getByTestId('payment-row').filter({ hasText: hours });
  await expect(hoursRow.getByTestId('payment-amount')).toHaveText('est. $1,000.00');
  await expect(payments.getByTestId('payment-label').filter({ hasText: `Retainer for ${monthYear(next)}` })).toHaveCount(0);
  await expect(payments.getByTestId('payment-label').first()).toHaveText(oldest);

  // The invoiced amount replaces the estimate.
  await hoursRow.getByRole('button', { name: `Set invoiced amount for ${hours}` }).click();
  const invoice = page.getByRole('form', { name: `Invoiced amount for ${hours}` });
  await expect(invoice.getByLabel('Invoiced ($)')).toHaveValue('1000.00');
  await invoice.getByLabel('Invoiced ($)').fill('1150');
  await invoice.getByLabel('Invoice number').fill('INV-1001');
  await invoice.getByRole('button', { name: 'Yes, save' }).click();
  await expect(invoice).toBeHidden();
  await expect(page.getByTestId('worlds-notice')).toHaveText(`Saved the invoiced amount for ${hours}.`);
  await expect(hoursRow.getByTestId('payment-amount')).toHaveText('$1,150.00');
  await expect(hoursRow.getByTestId('payment-invoice')).toHaveText('Invoice INV-1001');
  await expect(hoursRow.getByTestId('payment-status')).toHaveText('Expected');

  expect(await overflows(page)).toEqual([]);
});
