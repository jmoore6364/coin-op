import { expect, test } from '@playwright/test';

// Lives (#7): add, edit and cancel a subscription for the selected player.

test('add, edit and cancel a subscription', async ({ page }) => {
  const vendor = `E2E Streaming ${Date.now()}`;
  await page.goto('/lives');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText(/LIVES|SUBSCRIPTIONS/);
  await expect(page.getByText('Every recurring charge for Acme LLC.', { exact: true })).toBeVisible();

  const table = page.getByRole('region', { name: 'Subscriptions' });
  const row = table.getByRole('row').filter({ hasText: vendor });
  const total = page.getByTestId('monthly-total');
  const totalBefore = await total.textContent();

  // Add: $119.88 a year shows as $9.99 a month.
  await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a subscription' });
  await form.getByLabel('Vendor').fill(vendor);
  await form.getByLabel('Plan').fill('Family');
  await form.getByLabel('Price (USD)').fill('119.88');
  await form.getByLabel('Billed').selectOption('Yearly');
  await form.getByLabel('Next bill').fill('2027-03-01');
  await form.getByRole('button', { name: 'SAVE' }).click();

  await expect(form).toBeHidden();
  await expect(row).toContainText('$119.88/yr');
  await expect(row).toContainText('$9.99');
  await expect(row).toContainText('Mar 1, 2027');
  await expect(total).not.toHaveText(totalBefore ?? '');

  // Edit: switch to monthly.
  await row.getByRole('button', { name: `Edit ${vendor}` }).click();
  const edit = page.getByRole('form', { name: 'Edit subscription' });
  await expect(edit.getByLabel('Price (USD)')).toHaveValue('119.88');
  await edit.getByLabel('Price (USD)').fill('12.50');
  await edit.getByLabel('Billed').selectOption('Monthly');
  await edit.getByRole('button', { name: 'SAVE' }).click();
  await expect(row).toContainText('$12.50/mo');

  // A bad price is caught before it reaches the API.
  await row.getByRole('button', { name: `Edit ${vendor}` }).click();
  await edit.getByLabel('Price (USD)').fill('12.5.0');
  await edit.getByRole('button', { name: 'SAVE' }).click();
  await expect(edit.getByRole('alert')).toContainText('dollars and cents');
  await edit.getByRole('button', { name: 'Close' }).click();

  // Cancel: asks first, then leaves the active list but shows under "Show cancelled".
  await row.getByRole('button', { name: `Cancel ${vendor}` }).click();
  await row.getByRole('button', { name: 'Yes, cancel' }).click();
  await expect(row).toHaveCount(0);
  await expect(total).toHaveText(totalBefore ?? '');

  await page.getByLabel('Show cancelled').check();
  await expect(row).toContainText('cancelled');
});

// Drained life (#8): unused for 60 days, it shows as drained until kept or cancelled.

function isoDay(daysFromToday: number): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

test('an unused subscription drains a life until it is kept', async ({ page }) => {
  const vendor = `E2E Gym ${Date.now()}`;
  await page.goto('/lives');

  const row = page.getByRole('region', { name: 'Subscriptions' }).getByRole('row').filter({ hasText: vendor });
  const drainedCount = page.getByTestId('drained-count');
  const before = Number(await drainedCount.textContent());

  await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a subscription' });
  await form.getByLabel('Vendor').fill(vendor);
  await form.getByLabel('Price (USD)').fill('40');
  await form.getByLabel('Next bill').fill(isoDay(20));
  await form.getByLabel('Last used').fill(isoDay(-90));
  await form.getByRole('button', { name: 'SAVE' }).click();

  await expect(row).toContainText(/DRAINED|unused 60\+ days/);
  await expect(drainedCount).toHaveText(String(before + 1));

  // Keep it: the badge goes and the Keep button with it, without the columns moving.
  const nextBillHeader = page.getByRole('columnheader', { name: 'Next bill' });
  const columnBefore = await nextBillHeader.boundingBox();
  await row.getByRole('button', { name: `Keep ${vendor}` }).click();
  await expect(row).not.toContainText(/DRAINED|unused 60\+ days/);
  await expect(row.getByRole('button', { name: `Keep ${vendor}` })).toHaveCount(0);
  await expect(drainedCount).toHaveText(String(before));
  expect(await nextBillHeader.boundingBox()).toEqual(columnBefore);

  // Clean up.
  await row.getByRole('button', { name: `Cancel ${vendor}` }).click();
  await row.getByRole('button', { name: 'Yes, cancel' }).click();
  await expect(row).toHaveCount(0);
});

// All view (#9): every player's subscriptions in one list, with money totals kept per player.

test('the All view lists every player but never adds their money together', async ({ page }) => {
  const vendor = `E2E Cloud ${Date.now()}`;
  await page.goto('/lives');

  const whose = page.getByRole('group', { name: 'Whose subscriptions' });
  const row = page.getByRole('region', { name: 'Subscriptions' }).getByRole('row').filter({ hasText: vendor });

  await whose.getByRole('button', { name: /ALL PLAYERS|All/ }).click();
  await expect(page.getByText('Every recurring charge for all players. Money totals stay per player.')).toBeVisible();
  await expect(page.getByRole('columnheader', { name: 'Player' })).toBeVisible();

  // No combined figure: one monthly total per player, and no per-year total.
  await expect(page.getByTestId('monthly-total')).toHaveCount(0);
  await expect(page.getByText(/^Acme LLC per month/)).toBeVisible();
  await expect(page.getByText(/^Personal per month/)).toBeVisible();
  await expect(page.getByText(/^Per year/)).toHaveCount(0);

  // Adding from the All view asks which player it belongs to.
  await page.getByRole('button', { name: /EXTRA LIFE|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a subscription' });
  await expect(form.getByLabel('Player')).toHaveValue('0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01');
  await form.getByLabel('Player').selectOption({ label: 'Personal' });
  await form.getByLabel('Vendor').fill(vendor);
  await form.getByLabel('Price (USD)').fill('3');
  await form.getByLabel('Next bill').fill('2027-04-01');
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(row.getByRole('cell').nth(1)).toHaveText('Personal');

  // Back on the business player it is not listed; the choice sticks across a reload.
  await whose.getByRole('button', { name: 'Acme LLC' }).click();
  await expect(page.getByRole('columnheader', { name: 'Player' })).toHaveCount(0);
  await expect(row).toHaveCount(0);
  await whose.getByRole('button', { name: /ALL PLAYERS|All/ }).click();
  await page.reload();
  await expect(whose.getByRole('button', { name: /ALL PLAYERS|All/ })).toHaveAttribute('aria-pressed', 'true');

  // Clean up.
  await row.getByRole('button', { name: `Cancel ${vendor}` }).click();
  await row.getByRole('button', { name: 'Yes, cancel' }).click();
  await expect(row).toHaveCount(0);
});
