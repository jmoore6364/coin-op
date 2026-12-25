import { expect, Page, test } from '@playwright/test';

// Coins + Lives (#15): link a charge to a subscription, so its last-billed date comes from the bank; then unlink it.
// Made-up sample data only.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

async function addSubscription(page: Page, vendor: string): Promise<void> {
  await page.goto('/lives');
  await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a subscription' });
  await form.getByLabel('Vendor').fill(vendor);
  await form.getByLabel('Price (USD)').fill('15.00');
  await form.getByLabel('Billed').selectOption('Monthly');
  await form.getByLabel('Next bill').fill('2027-03-05');
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
}

async function addCardWithStatement(page: Page, name: string, last4: string, csv: string): Promise<void> {
  await page.goto('/coins');
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Bank or card issuer').fill('Sample Card');
  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();

  await page.getByRole('button', { name: `Import a statement into ${name}` }).click();
  const panel = page.getByRole('region', { name: `Import a statement into ${name}` });
  await panel.getByLabel('Statement file').setInputFiles({ name: 'february.csv', mimeType: 'text/plain', buffer: Buffer.from(csv, 'utf-8') });
  await panel.getByLabel('Column layout').selectOption({ label: 'Signed amount' });
  await panel.getByLabel('Date format').fill('yyyy-MM-dd');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await panel.getByRole('button', { name: 'IMPORT 2 ROWS' }).click();
  await expect(panel.getByTestId('import-result')).toHaveText('Imported 2 rows, skipped 0 already imported.');
  await panel.getByRole('button', { name: 'Close import' }).click();
}

/** The subscription's last-billed cell on the Lives page. It follows the link a moment later, so reload until it does. */
async function expectLastBilled(page: Page, vendor: string, text: string): Promise<void> {
  await page.goto('/lives');
  const row = page.getByRole('region', { name: 'Subscriptions' }).getByRole('row').filter({ hasText: vendor });
  await expect(async () => {
    await page.reload();
    await expect(row.getByTestId('last-billed')).toHaveText(text, { timeout: 1_000 });
  }).toPass({ timeout: 20_000 });
}

test('link a charge to a subscription and see its last-billed date, then unlink it', async ({ page }) => {
  const stamp = Date.now();
  const vendor = `E2E Music ${stamp}`;
  // Letters, not digits: imports mask long digit runs in descriptions (they may be account numbers).
  const charge = `Sample Music charge ${String(stamp).replace(/\d/g, (d) => 'abcdefghij'[Number(d)])}`;
  const name = `E2E Link Card ${stamp}`;
  const last4 = randomLast4();
  const csv = ['Date,Description,Amount', `2026-02-05,${charge},-15.00`, '2026-02-09,Sample Refund,15.00'].join('\n');

  await addSubscription(page, vendor);
  await expectLastBilled(page, vendor, '—');
  await addCardWithStatement(page, name, last4, csv);

  const list = page.getByRole('table', { name: 'Transactions' });
  await page.getByRole('combobox', { name: 'Account', exact: true }).selectOption({ label: `${name} •••• ${last4}` });
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: 'February 2026' });
  await expect(list.getByRole('row')).toHaveCount(3);
  // Money in is not a bill.
  await expect(list.getByRole('button', { name: 'Subscription for Sample Refund' })).toHaveCount(0);

  // Link the charge to one of Acme's active subscriptions.
  await list.getByRole('button', { name: `Subscription for ${charge}` }).click();
  const picker = page.getByRole('group', { name: `Subscription for ${charge}` });
  await picker.getByLabel(/Subscription it pays for|Life it pays for/).selectOption({ label: vendor });
  await picker.getByRole('button', { name: 'LINK' }).click();
  await expect(picker).toBeHidden();
  const row = list.getByRole('row').filter({ hasText: charge });
  await expect(row.getByTestId('subscription-pill')).toHaveText(new RegExp(`: ${vendor}$`));
  // A linked charge stays with its player.
  await expect(row.getByRole('button', { name: `Move ${charge}` })).toHaveCount(0);

  await expectLastBilled(page, vendor, 'Feb 5, 2026');

  // Unlink: the subscription has no bill from the bank again.
  await page.goto('/coins');
  await page.getByRole('combobox', { name: 'Account', exact: true }).selectOption({ label: `${name} •••• ${last4}` });
  await page.getByRole('combobox', { name: 'Month', exact: true }).selectOption({ label: 'February 2026' });
  await list.getByRole('button', { name: `Subscription for ${charge}` }).click();
  await page.getByRole('group', { name: `Subscription for ${charge}` }).getByRole('button', { name: 'Unlink' }).click();
  await expect(row.getByTestId('subscription-pill')).toHaveCount(0);

  await expectLastBilled(page, vendor, '—');
});
