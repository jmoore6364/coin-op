import { expect, test } from '@playwright/test';

// Coins (#10): bank and card accounts per player, keeping only the last four digits.

function randomLast4(): string {
  return String(Math.floor(Math.random() * 10_000)).padStart(4, '0');
}

test('add, edit, close and reopen an account', async ({ page }) => {
  const name = `E2E Operating ${Date.now()}`;
  const last4 = randomLast4();
  await page.goto('/coins');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText(/COINS|MONEY/);
  await expect(page.getByText('Bank and card accounts for Acme LLC.', { exact: false })).toBeVisible();

  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  const openCount = page.getByTestId('open-count');
  const before = Number(await openCount.textContent());

  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Checking' });
  await form.getByLabel('Bank or card issuer').fill('Sample Bank');

  // A full number pasted by mistake is refused and cleared, never cut down and saved.
  await form.getByLabel('Last 4 digits').fill('4111111111111111');
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form.getByRole('alert')).toContainText('only the last four digits');
  await expect(form.getByLabel('Last 4 digits')).toHaveValue('');

  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
  await expect(row).toContainText(`•••• ${last4}`);
  await expect(row).toContainText('Sample Bank');
  await expect(openCount).toHaveText(String(before + 1));

  // Edit: it becomes a savings account.
  await row.getByRole('button', { name: `Edit ${name}` }).click();
  const edit = page.getByRole('form', { name: 'Edit account' });
  await expect(edit.getByLabel('Last 4 digits')).toHaveValue(last4);
  await edit.getByLabel('Type').selectOption({ label: 'Savings' });
  await edit.getByRole('button', { name: 'SAVE' }).click();
  await expect(row.getByRole('cell').nth(1)).toHaveText('Savings');

  // Adding the same kind with the same digits again is refused.
  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  await form.getByLabel('Name').fill(`${name} twin`);
  await form.getByLabel('Type').selectOption({ label: 'Savings' });
  await form.getByLabel('Last 4 digits').fill(last4);
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form.getByRole('alert')).toContainText(`already has a savings account ending in ${last4}`);
  await form.getByRole('button', { name: 'Close' }).click();

  // Close asks first, then the account only shows under "Show closed", where it can be reopened.
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
  await expect(openCount).toHaveText(String(before));

  await page.getByLabel('Show closed').check();
  await expect(row).toContainText('closed');
  await row.getByRole('button', { name: `Reopen ${name}` }).click();
  await expect(row).not.toContainText('closed');
  await expect(openCount).toHaveText(String(before + 1));

  // Clean up.
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(openCount).toHaveText(String(before));
});

test('accounts belong to one player and there is no All view', async ({ page }) => {
  const name = `E2E Card ${Date.now()}`;
  await page.goto('/coins');
  await expect(page.getByRole('group', { name: 'Whose subscriptions' })).toHaveCount(0);

  await page.getByRole('button', { name: /COIN SLOT|ADD ACCOUNT/ }).click();
  const form = page.getByRole('form', { name: 'Add an account' });
  await form.getByLabel('Name').fill(name);
  await form.getByLabel('Type').selectOption({ label: 'Credit card' });
  await form.getByLabel('Last 4 digits').fill(randomLast4());
  await form.getByRole('button', { name: 'SAVE' }).click();

  const row = page.getByRole('region', { name: 'Accounts' }).getByRole('row').filter({ hasText: name });
  await expect(row).toBeVisible();

  // Switch to Personal: the business card is not there.
  await page.getByRole('button', { name: /Switch player/ }).click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(page.getByText('Bank and card accounts for Personal.', { exact: false })).toBeVisible();
  await expect(row).toHaveCount(0);

  // Back to the business to clean up.
  await page.getByRole('button', { name: /Switch player/ }).click();
  await page.getByRole('menuitemradio', { name: /Acme LLC/ }).click();
  await row.getByRole('button', { name: `Close ${name}` }).click();
  await row.getByRole('button', { name: 'Yes, close' }).click();
  await expect(row).toHaveCount(0);
});
