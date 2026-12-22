import { expect, test } from '@playwright/test';

// Lives (#7): add, edit and cancel a subscription for the selected player.

test('add, edit and cancel a subscription', async ({ page }) => {
  const vendor = `E2E Streaming ${Date.now()}`;
  await page.goto('/lives');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText(/LIVES|SUBSCRIPTIONS/);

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
