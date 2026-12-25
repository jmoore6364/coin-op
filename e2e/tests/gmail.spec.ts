import { expect, test } from '@playwright/test';

// Receipts: Gmail pickup (#18). The preview runs the sample mail provider: Connect signs in nowhere and goes
// straight back to the app, and the mailbox holds two made-up receipts (a PDF attachment and an HTML-only message).

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

test('connect Gmail, pick up receipts once, see them on the receipts page, and disconnect', async ({ page }) => {
  await page.goto('/home');
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: /Options/ }).click();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('OPTIONS');

  const card = page.getByRole('region', { name: 'Ticket mail slot' });
  const status = card.getByTestId('mailbox-status');
  await expect(status).toBeVisible();
  // A preview left running may still be connected from an earlier run.
  if ((await status.textContent())?.includes('Connected')) {
    await card.getByRole('button', { name: 'Disconnect', exact: true }).click();
    await card.getByRole('button', { name: 'Yes, disconnect' }).click();
  }
  await expect(status).toHaveText('Not connected');
  await expect(card).toContainText('Receipts will be filed under Acme LLC');

  // Only the button starts the sign-in; the provider sends the browser back to Settings.
  await card.getByRole('button', { name: 'Connect Gmail' }).click();
  await expect(page.getByTestId('sign-in-outcome')).toHaveText('Gmail is connected.');
  await expect(page).toHaveURL(/\/settings$/);
  await expect(status).toHaveText('Connected');
  await expect(card.getByTestId('mailbox-account')).toHaveText('receipts@example.com');
  await expect(card.getByTestId('mailbox-entity')).toHaveText('Acme LLC');
  await expect(card).toContainText('Picks up only when you click Pick up now.');

  await card.getByRole('button', { name: 'Pick up now' }).click();
  await expect(card.getByTestId('pickup-result')).toHaveText(/Picked up 2 receipts from 2 messages\.|No new receipts\./);
  await expect(card.getByTestId('mailbox-last-pickup')).not.toHaveText('Not yet');

  // A message is never picked up twice.
  await card.getByRole('button', { name: 'Pick up now' }).click();
  await expect(card.getByTestId('pickup-result')).toHaveText('No new receipts.');

  // The receipts are the business's, from email: the attached PDF, and the HTML-only message itself.
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: /Tickets/ }).click();
  const list = page.getByRole('region', { name: 'Receipts' });
  const pdf = list.getByRole('row').filter({ hasText: 'Sample Store invoice.pdf' });
  await expect(pdf).toHaveCount(1);
  await expect(pdf).toContainText('PDF');
  await expect(pdf.getByTestId('source-email')).toHaveText('email');
  const message = list.getByRole('row').filter({ hasText: 'Sample Cafe receipt.html' });
  await expect(message).toContainText('Email message');

  // The message is shown sandboxed: no scripts, no remote content.
  const href = await message.getByRole('link', { name: 'Preview Sample Cafe receipt.html' }).getAttribute('href');
  const response = await page.request.get(href!);
  expect(response.headers()['content-type']).toBe('text/html; charset=utf-8');
  expect(response.headers()['content-security-policy']).toContain('sandbox');
  expect(await response.text()).toContain('Sample Cafe');

  // Personal does not see them.
  const player = page.getByRole('button', { name: 'Switch player (business or personal)' });
  await player.click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(player).toContainText('Personal');
  await expect(list.getByRole('row').filter({ hasText: 'Sample Store invoice.pdf' })).toHaveCount(0);
  await player.click();
  await page.getByRole('menuitemradio', { name: /Acme LLC/ }).click();

  // Disconnect asks first.
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: /Options/ }).click();
  await card.getByRole('button', { name: 'Disconnect', exact: true }).click();
  await card.getByRole('button', { name: 'No', exact: true }).click();
  await expect(status).toHaveText('Connected');
  await card.getByRole('button', { name: 'Disconnect', exact: true }).click();
  await card.getByRole('button', { name: 'Yes, disconnect' }).click();
  await expect(status).toHaveText('Not connected');
});

test('settings use plain names with arcade mode off', async ({ page }) => {
  await page.goto('/settings');
  await page.getByLabel('Arcade mode').uncheck();
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('SETTINGS');
  await expect(page.getByRole('region', { name: 'Gmail receipts' })).toContainText('read-only');
});
