import { expect, type Page, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { overflows } from './tables';

// Payroll (#43): pay runs entered by hand or imported from a payroll export through a column mapping, with totals by month
// and year for one player. Made-up labels, figures and column layout only; the "SSN", "EIN" and account numbers in the file
// are invented, only shaped like real ones, and must never show or be kept. Dates are in fixed past years, so the tests never
// depend on today.

startInArcadeMode();

const ACME = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';
const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

function csvFile(name: string, text: string) {
  return { name, mimeType: 'text/csv', buffer: Buffer.from(text, 'utf8') };
}

test('a pay run is added by hand, warned about, edited, counted in the totals and deleted', async ({ page }) => {
  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/payroll');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText('PAYROLL');
  await expect(page.getByText(/it does not run payroll or move money/)).toBeVisible();

  await page.getByRole('button', { name: '+ ADD PAY RUN' }).click();
  const form = page.getByRole('form', { name: 'Add a pay run' });
  await form.getByLabel('Pay date').fill('2025-01-15');
  await form.getByLabel('Period start').fill('2025-01-01');
  await form.getByLabel('Period end').fill('2025-01-15');
  // An ID number is never taken as the employee label.
  await form.getByLabel('Employee').fill('900-12-3456');
  await form.getByLabel('Gross pay').fill('5000');
  await form.getByLabel('Net pay').fill('3600');
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form.getByRole('alert')).toHaveText('Use a name or a label such as Owner. An ID or account number is never kept.');

  await form.getByLabel('Employee').fill('Owner');
  await form.getByLabel('Taxes withheld').fill('1100');
  await form.getByLabel('Other deductions').fill('250');
  await form.getByLabel('Employer taxes').fill('382.50');
  await form.getByLabel('Fees').fill('45');
  // Net pay that does not add up is a warning, not an error.
  await expect(form.getByTestId('payrun-form-warning')).toContainText('Net pay $3,600.00 is not gross minus taxes withheld and other deductions ($3,650.00).');
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form).toBeHidden();
  await expect(page.getByTestId('payroll-notice')).toContainText('Saved. Net pay $3,600.00');

  // The page moves to the pay run's year.
  await expect(page.getByTestId('payroll-year')).toHaveValue('2025');
  const runs = page.getByRole('region', { name: 'Pay runs in 2025' });
  await expect(runs).toHaveAttribute('aria-busy', 'false');
  const owner = runs.getByTestId('payrun-row').filter({ hasText: 'Owner' });
  await expect(owner.getByTestId('payrun-gross')).toHaveText('$5,000.00');
  await expect(owner.getByTestId('payrun-warning')).toHaveText('check net');

  await owner.getByRole('button', { name: 'Edit pay run of Jan 15, 2025 for Owner' }).click();
  const edit = page.getByRole('form', { name: 'Edit pay run' });
  await expect(edit.getByLabel('Gross pay')).toHaveValue('5000.00');
  await edit.getByLabel('Net pay').fill('3650');
  await expect(edit.getByTestId('payrun-form-warning')).toHaveCount(0);
  await edit.getByRole('button', { name: 'SAVE' }).click();
  await expect(edit).toBeHidden();
  await expect(owner.getByTestId('payrun-net')).toHaveText('$3,650.00');
  await expect(owner.getByTestId('payrun-warning')).toHaveCount(0);

  // A second one in January; the same pay date, employee and gross again is refused.
  for (const attempt of ['first', 'again']) {
    await page.getByRole('button', { name: '+ ADD PAY RUN' }).click();
    const add = page.getByRole('form', { name: 'Add a pay run' });
    await add.getByLabel('Pay date').fill('2025-01-31');
    await add.getByLabel('Period start').fill('2025-01-16');
    await add.getByLabel('Period end').fill('2025-01-31');
    await add.getByLabel('Employee').fill('Sample Employee');
    await add.getByLabel('Gross pay').fill('1000');
    await add.getByLabel('Taxes withheld').fill('200');
    await add.getByLabel('Net pay').fill('800');
    await add.getByRole('button', { name: 'SAVE' }).click();
    if (attempt === 'first') await expect(add).toBeHidden();
    else {
      await expect(add.getByRole('alert')).toHaveText('A pay run with that pay date, employee and gross pay is already recorded.');
      await add.getByRole('button', { name: 'Close' }).click();
    }
  }

  const totals = page.getByRole('region', { name: 'Payroll totals for 2025' });
  await expect(totals).toHaveAttribute('aria-busy', 'false');
  await expect(totals.getByTestId('year-runs')).toHaveText('2');
  await expect(totals.getByTestId('year-gross')).toHaveText('$6,000.00');
  await expect(totals.getByTestId('year-net')).toHaveText('$4,450.00');
  await expect(totals.getByTestId('year-cost')).toHaveText('$6,427.50');
  await expect(totals.getByTestId('total-month')).toHaveText(['January', 'Year 2025']);
  await expect(totals.getByTestId('total-gross')).toHaveText(['$6,000.00', '$6,000.00']);

  // Delete asks first; No calls it off.
  const second = runs.getByTestId('payrun-row').filter({ hasText: 'Sample Employee' });
  await second.getByRole('button', { name: 'Delete pay run of Jan 31, 2025 for Sample Employee' }).click();
  await second.getByRole('button', { name: 'No' }).click();
  await expect(runs.getByTestId('payrun-row')).toHaveCount(2);
  await second.getByRole('button', { name: 'Delete pay run of Jan 31, 2025 for Sample Employee' }).click();
  await second.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(runs.getByTestId('payrun-row')).toHaveCount(1);
  await expect(totals.getByTestId('year-gross')).toHaveText('$5,000.00');

  // Totals are per player: Personal has no pay runs in 2025.
  await switchPlayer(page, 'Personal');
  await expect(runs).toHaveAttribute('aria-busy', 'false');
  await expect(runs.getByTestId('payrun-row')).toHaveCount(0);
  await expect(runs).toContainText('No pay runs in 2025.');
  await expect(totals.getByTestId('year-gross')).toHaveText('$0.00');
});

test('a payroll export is imported through a column mapping, ignored columns are never kept, and a re-import skips it', async ({ page }) => {
  const ssn = '900-55-1234';
  const ein = '98-7650001';
  const account = '000555666777';
  const csv = [
    'Check Date,Worker,SSN,Employer EIN,Period Begin,Period End,Gross,EE Taxes,ER Taxes,Service Fee,Deductions,Net,Bank Account',
    `1/15/2024,Owner,${ssn},${ein},1/1/2024,1/15/2024,"5,000.00",1100.00,382.50,45.00,250.00,"3,650.00",${account}`,
    `1/31/2024,Owner,${ssn},${ein},1/16/2024,1/31/2024,5000,1100,382.50,45,250,3600,${account}`,
    `2/30/2024,Owner,${ssn},${ein},2/1/2024,2/15/2024,5000,1100,382.50,45,250,3650,${account}`,
  ].join('\n');

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/payroll');
  // The saved mapping loads into the form when the panel opens: wait for it, so it cannot overwrite what is typed below.
  const settings = page.waitForResponse((r) => r.url().includes('/api/payroll/imports/settings') && r.request().method() === 'GET');
  await page.getByRole('button', { name: 'IMPORT CSV' }).click();
  await settings;
  const panel = page.getByRole('region', { name: 'Import pay runs into Acme LLC' });
  await expect(panel.getByLabel('Gross pay column')).toHaveValue('Gross Pay');

  await panel.getByLabel('Payroll export').setInputFiles(csvFile('payroll.csv', csv));
  await panel.getByLabel('Pay date column').fill('Check Date');
  await panel.getByLabel('Period start column').fill('Period Begin');
  await panel.getByLabel('Period end column').fill('Period End');
  await panel.getByLabel('Employee column').fill('Worker');
  await panel.getByLabel('Gross pay column').fill('Gross');
  await panel.getByLabel('Net pay column').fill('Net');
  await panel.getByLabel('Taxes withheld column').fill('EE Taxes');
  await panel.getByLabel('Employer taxes column').fill('ER Taxes');
  await panel.getByLabel('Fees column').fill('Service Fee');
  await panel.getByLabel('Other deductions column').fill('Deductions');
  await panel.getByRole('button', { name: 'PREVIEW' }).click();

  await expect(panel.getByTestId('payroll-preview-new')).toHaveText('2');
  await expect(panel.getByTestId('payroll-preview-problems')).toHaveText('1');
  await expect(panel).toContainText('Line 4: the pay date does not match M/d/yyyy.');
  await expect(panel.getByTestId('payroll-column').filter({ hasText: 'SSN' })).toHaveText('SSN → ignored, not kept');
  await expect(panel.getByTestId('payroll-column').filter({ hasText: 'Employer EIN' })).toHaveText('Employer EIN → ignored, not kept');
  await expect(panel.getByTestId('payroll-column').filter({ hasText: 'Bank Account' })).toHaveText('Bank Account → ignored, not kept');
  await expect(panel.getByTestId('payroll-column').filter({ hasText: 'Gross' })).toHaveText('Gross → Gross pay');
  await expect(panel.getByTestId('payroll-preview-warning')).toHaveCount(1);
  await expect(page.locator('main')).not.toContainText(ssn);
  // The preview's table fits the page at 1280 pixels.
  expect(await overflows(page)).toEqual([]);

  await panel.getByRole('button', { name: 'IMPORT 2 PAY RUNS' }).click();
  await expect(panel.getByTestId('payroll-import-result')).toHaveText('Imported 2 pay runs, skipped 0 already recorded, 1 unreadable.');

  // The same file again: both are recorded already.
  await panel.getByRole('button', { name: 'PREVIEW' }).click();
  await expect(panel.getByTestId('payroll-preview-new')).toHaveText('0');
  await expect(panel.getByTestId('payroll-preview-recorded')).toHaveText('2');
  await expect(panel.getByRole('button', { name: 'IMPORT 0 PAY RUNS' })).toBeDisabled();

  // The mapping is kept for the next import.
  await panel.getByRole('button', { name: 'Close import' }).click();
  await page.getByRole('button', { name: 'IMPORT CSV' }).click();
  await expect(panel.getByLabel('Gross pay column')).toHaveValue('Gross');
  await expect(panel.getByLabel('Fees column')).toHaveValue('Service Fee');
  await panel.getByRole('button', { name: 'Close import' }).click();

  await page.getByTestId('payroll-year').selectOption('2024');
  const runs = page.getByRole('region', { name: 'Pay runs in 2024' });
  await expect(runs).toHaveAttribute('aria-busy', 'false');
  await expect(runs.getByTestId('payrun-row')).toHaveCount(2);
  await expect(runs.getByTestId('payrun-date')).toHaveText(['Jan 31, 2024', 'Jan 15, 2024']);
  await expect(runs.getByTestId('payrun-warning')).toHaveCount(1);
  await expect(runs.getByText('imported')).toHaveCount(2);
  await expect(page.getByRole('region', { name: 'Payroll totals for 2024' }).getByTestId('year-gross')).toHaveText('$10,000.00');

  // Nothing of the ignored columns came back from the API.
  const stored = await (await page.request.get(`/api/payroll/pay-runs?entityId=${ACME}&year=2024`)).text();
  for (const secret of [ssn, ein, account]) expect(stored).not.toContain(secret);
  await expect(page.locator('main')).not.toContainText(ssn);
});
