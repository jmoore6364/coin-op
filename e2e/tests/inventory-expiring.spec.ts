import { expect, test, type Page } from '@playwright/test';

// Inventory (#29): expiring items. A document within 30 days of its expiry date flashes, one past it is marked expired, until
// it is refreshed: a new version with a later date, or a new date. Made-up files only.

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label} for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

/** A local date, days from today, as the date inputs want it (YYYY-MM-DD). */
function day(offset: number): string {
  const d = new Date();
  d.setDate(d.getDate() + offset);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => localStorage.removeItem('coinop.arcadeMode'));
});

async function upload(page: Page, type: string, title: string, expiresOn: string) {
  const form = page.getByRole('form', { name: 'Upload a document' });
  await form.getByLabel('Type').selectOption({ label: type });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Expires on (optional)').fill(expiresOn);
  await form.getByLabel('Choose a document file').setInputFiles({ name: `${title}.pdf`, mimeType: 'application/pdf', buffer: pdf(title) });
  await form.getByRole('button', { name: 'UPLOAD' }).click();
  await expect(page.getByTestId('vault-uploaded')).toHaveText(`Uploaded ${title}`);
}

test('expiring items flash, expired ones are marked, until refreshed', async ({ page }) => {
  const stamp = Date.now();
  const coi = `Sample COI ${stamp}`;
  const license = `Sample license ${stamp}`;
  const w9 = `Sample W-9 ${stamp}`;

  await page.goto('/inventory');
  const list = page.getByRole('region', { name: 'Documents' });
  const strip = page.getByRole('region', { name: 'Power-ups' });
  await expect(list).toHaveAttribute('aria-busy', 'false');

  await upload(page, 'Certificate of insurance', coi, day(12));
  await upload(page, 'License', license, day(-3));
  await upload(page, 'W-9', w9, day(200));

  const coiRow = list.getByRole('row', { name: coi, exact: true });
  const licenseRow = list.getByRole('row', { name: license, exact: true });
  const w9Row = list.getByRole('row', { name: w9, exact: true });

  // Expiring: a pulsing warning badge. Expired: critical, still. Far off: no badge.
  const coiBadge = coiRow.getByTestId('vault-expiry-state');
  await expect(coiBadge).toHaveText('expires in 12 days');
  await expect(coiBadge).toHaveClass(/pill-flash/);
  expect(await coiBadge.evaluate((el) => getComputedStyle(el).animationName)).toBe('pill-flash');
  const licenseBadge = licenseRow.getByTestId('vault-expiry-state');
  await expect(licenseBadge).toHaveText('expired');
  await expect(licenseBadge).toHaveClass(/pill-crit/);
  await expect(licenseBadge).not.toHaveClass(/pill-flash/);
  await expect(w9Row.getByTestId('vault-expiry-state')).toHaveCount(0);
  await expect(list.getByTestId('vault-expiry-tally')).toBeVisible();

  // The power-up strip flashes too.
  await coiRow.getByRole('button', { name: `Pin ${coi}` }).click();
  const tile = strip.getByRole('listitem', { name: coi });
  await expect(tile.getByTestId('power-up-expiry')).toHaveText('expires in 12 days');
  await expect(tile.getByTestId('power-up-expiry')).toHaveClass(/pill-flash/);

  // With reduced motion the badge stays, without the animation.
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await expect(coiBadge).toBeVisible();
  expect(await coiBadge.evaluate((el) => getComputedStyle(el).animationName)).toBe('none');
  await page.emulateMedia({ reducedMotion: 'no-preference' });

  // Refreshed with a new date: no badge, in the list or the strip, and it is in the activity log.
  await coiRow.getByRole('button', { name: `Change the expiry date of ${coi}` }).click();
  const dateForm = list.getByRole('form', { name: `Expiry date of ${coi}` });
  await dateForm.getByLabel(`New expiry date for ${coi}`).fill(day(400));
  await dateForm.getByRole('button', { name: 'SAVE DATE' }).click();
  await expect(dateForm).toHaveCount(0);
  await expect(coiRow.getByTestId('vault-expiry-state')).toHaveCount(0);
  await expect(tile.getByTestId('power-up-expiry')).toHaveCount(0);
  await coiRow.getByRole('button', { name: `Details of ${coi}` }).click();
  await expect(list.getByRole('list', { name: `Activity of ${coi}` }).getByTestId('vault-audit-action')).toContainText(['Expiry date changed']);
  await coiRow.getByRole('button', { name: `Details of ${coi}` }).click();

  // Refreshed with a new version that has a later date.
  await licenseRow.getByRole('button', { name: `Upload a new version of ${license}` }).click();
  const versionForm = list.getByRole('form', { name: `New version of ${license}` });
  await versionForm
    .getByLabel(`New version file for ${license}`)
    .setInputFiles({ name: 'renewed.pdf', mimeType: 'application/pdf', buffer: pdf(`${license} renewed`) });
  await versionForm.getByLabel('New expiry date (optional)').fill(day(365));
  await versionForm.getByRole('button', { name: 'UPLOAD VERSION' }).click();
  await expect(licenseRow.getByTestId('vault-version')).toContainText('v2');
  await expect(licenseRow.getByTestId('vault-expiry-state')).toHaveCount(0);

  // It stays refreshed after a reload.
  await page.reload();
  await expect(list).toHaveAttribute('aria-busy', 'false');
  await expect(coiRow.getByTestId('vault-expiry-state')).toHaveCount(0);
  await expect(licenseRow.getByTestId('vault-expiry-state')).toHaveCount(0);

  // Tidy the strip for the other tests.
  await coiRow.getByRole('button', { name: `Unpin ${coi}` }).click();
  await expect(strip.getByRole('listitem', { name: coi })).toHaveCount(0);
});
