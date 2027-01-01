import { expect, type Page, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { setUpDepositToMatch } from './matching';
import { overflows } from './tables';

// The pages' tables fit a normal 1280-pixel window (Playwright's Desktop Chrome): no sideways scrollbar, and no row button
// cut off at the right edge. Buttons that don't fit on one line wrap onto a second one. Runs late, so the earlier tests
// have left rows in every table.

startInArcadeMode();

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

test('every table fits the page at 1280 pixels, for both players', async ({ page }) => {
  expect(page.viewportSize()?.width).toBe(1280);
  for (const player of ['Acme LLC', 'Personal']) {
    await page.goto('/home');
    await switchPlayer(page, player);
    for (const path of ['/inventory', '/levels', '/worlds', '/coins', '/receipts', '/lives', '/payroll']) {
      await page.goto(path);
      await expect(page.locator('main table').first()).toBeVisible();
      await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
      expect(await overflows(page), `${path} for ${player}`).toEqual([]);
    }
    // Lives with every player shown has one more column.
    await page.goto('/lives');
    await page.getByRole('button', { name: /ALL PLAYERS/ }).click();
    await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
    expect(await overflows(page), `/lives, all players`).toEqual([]);
  }
});

test('a contract’s expected payments table fits the page at 1280 pixels', async ({ page }) => {
  // Worlds (#39): the table shows only for a signed contract, after a click, so this test makes one.
  const entityId = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';
  const name = `Sample Client ${Date.now()}`;
  const created = await page.request.post(`/api/clients?entityId=${entityId}`, { data: { name, payerNames: [], contactNotes: null } });
  expect(created.ok()).toBe(true);
  const client = (await created.json()) as { id: string };
  const terms = { kind: 'Hourly', hourlyRateCents: 12_345, cadence: 'BiWeekly', expectedHours: 80 };
  const drafted = await page.request.post(`/api/clients/${client.id}/contracts?entityId=${entityId}`, {
    data: { title: 'Fits the page', startDate: '2026-01-05', endDate: null, terms },
  });
  expect(drafted.ok()).toBe(true);
  const contract = (await drafted.json()) as { id: string };
  expect((await page.request.post(`/api/clients/contracts/${contract.id}/sign?entityId=${entityId}`, { data: { signedOn: '2026-01-05' } })).ok()).toBe(true);

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/worlds');
  await page.getByRole('button', { name: `Open ${name}` }).click();
  await page.getByRole('button', { name: 'Expected payments of Fits the page' }).click();
  const payments = page.getByRole('region', { name: 'Expected payments of Fits the page' });
  await expect(payments).toHaveAttribute('aria-busy', 'false');
  await expect(payments.getByTestId('payment-row').first()).toBeVisible();
  expect(await overflows(page)).toEqual([]);
});

test('the match payments table fits the page at 1280 pixels', async ({ page }) => {
  // Worlds (#40): suggestions show only after a click, and only with a deposit to match, so this test makes one.
  const s = await setUpDepositToMatch(page.request);
  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/worlds');
  await page.getByRole('button', { name: 'MATCH PAYMENTS' }).click();
  const matching = page.getByRole('region', { name: 'Match payments' });
  await expect(async () => {
    await matching.getByRole('button', { name: 'Reload suggested matches' }).click();
    await expect(matching).toHaveAttribute('aria-busy', 'false');
    await expect(matching.getByTestId('suggestion-row').filter({ hasText: s.clientName }).first()).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  expect(await overflows(page)).toEqual([]);
});

test('a client’s requirements table fits the page at 1280 pixels', async ({ page }) => {
  // Worlds (#42): the table shows only for an open client, so this test makes one with a requirement.
  const entityId = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';
  const name = `Sample Client ${Date.now()}`;
  const created = await page.request.post(`/api/clients?entityId=${entityId}`, { data: { name, payerNames: [], contactNotes: null } });
  expect(created.ok()).toBe(true);
  const client = (await created.json()) as { id: string };
  const added = await page.request.post(`/api/clients/${client.id}/requirements?entityId=${entityId}`, {
    data: { type: 'WorkersCompForm', name: null, renewBy: '2099-06-30', recurrence: 'Yearly', documentId: null, notes: 'Sample note that is long enough to be cut short in its cell' },
  });
  expect(added.ok()).toBe(true);

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/worlds');
  await page.getByRole('button', { name: `Open ${name}` }).click();
  const requirements = page.getByRole('region', { name: `Requirements of ${name}` });
  await expect(requirements).toHaveAttribute('aria-busy', 'false');
  await expect(requirements.getByTestId('requirement-row').first()).toBeVisible();
  expect(await overflows(page)).toEqual([]);
  await requirements.getByRole('button', { name: "Delete Workers' comp form" }).click();
  await expect(requirements.getByRole('button', { name: 'Yes, delete' })).toBeVisible();
  expect(await overflows(page)).toEqual([]);
});

test('the payroll tables fit the page at 1280 pixels, with rows and a delete being asked about', async ({ page }) => {
  // Payroll (#43): this test makes pay runs with a long label and large figures in a year of their own.
  const entityId = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';
  for (const payDate of ['2023-06-15', '2023-06-30']) {
    const added = await page.request.post(`/api/payroll/pay-runs?entityId=${entityId}`, {
      data: {
        payDate, periodStart: '2023-06-01', periodEnd: payDate, employeeLabel: 'Sample Employee with a rather long label for its cell',
        grossCents: 123_456_789, employeeTaxesCents: 23_456_789, employerTaxesCents: 9_876_543, feesCents: 123_456,
        otherDeductionsCents: 1_234_567, netCents: 98_765_432,
      },
    });
    expect(added.ok()).toBe(true);
  }

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/payroll');
  await page.getByTestId('payroll-year').selectOption('2023');
  const runs = page.getByRole('region', { name: 'Pay runs in 2023' });
  await expect(runs).toHaveAttribute('aria-busy', 'false');
  await expect(runs.getByTestId('payrun-row')).toHaveCount(2);
  // The contract income view (#44) shows the same year's large payroll figures by month.
  const income = page.getByRole('region', { name: 'Contract income and payroll for 2023' });
  await expect(income).toHaveAttribute('aria-busy', 'false');
  await expect(income.getByTestId('income-month-row')).toHaveCount(13);
  expect(await overflows(page)).toEqual([]);
  await runs.getByRole('button', { name: /^Delete pay run of Jun 15, 2023/ }).click();
  await expect(runs.getByRole('button', { name: 'Yes, delete' })).toBeVisible();
  expect(await overflows(page)).toEqual([]);
});
