import { expect, test, type Page } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight, isoDay } from './days';
import { ACME } from './matching';
import { overflows } from './tables';

// Worlds (#42): a client's requirements (here a certificate of insurance linked to an Inventory document, and another
// document not due yet) and a contract ending in 20 days become levels through Clients' events. "Check now" on Levels asks
// Worlds too; the levels say where they came from, and come once. Made-up names and files only.

startInArcadeMode();
clearOfMidnight();

const switcher = (page: Page) => page.getByRole('button', { name: 'Switch player (business or personal)' });

async function switchPlayer(page: Page, name: string): Promise<void> {
  await switcher(page).click();
  await page.getByRole('menuitemradio', { name: new RegExp(name) }).click();
  await expect(switcher(page)).toContainText(name);
}

const pdf = (label: string) =>
  Buffer.from(`%PDF-1.4\n% ${label} for Acme LLC\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n`, 'ascii');

const local = (iso: string) => {
  const [y, m, d] = iso.split('-').map(Number);
  return new Date(y, m - 1, d);
};
const shortYear = (iso: string) => local(iso).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });
const yearOn = (iso: string) => {
  const [y, m, d] = iso.split('-').map(Number);
  const last = new Date(y + 1, m, 0).getDate();
  return `${y + 1}-${String(m).padStart(2, '0')}-${String(Math.min(d, last)).padStart(2, '0')}`;
};

test('client requirements and a contract ending soon become levels, once, labelled from Worlds', async ({ page }) => {
  const stamp = Date.now();
  const clientName = `Sample Client ${stamp}`;
  const contractTitle = `Support ${stamp}`;
  const coiTitle = `Sample COI ${stamp}`;
  const request = page.request;

  // An Inventory document to link, a client, and a signed contract that ends in 20 days.
  const uploaded = await request.post(`/api/documents/vault?entityId=${ACME}`, {
    multipart: { type: 'CertificateOfInsurance', title: coiTitle, file: { name: 'coi.pdf', mimeType: 'application/pdf', buffer: pdf(coiTitle) } },
  });
  expect(uploaded.status(), await uploaded.text()).toBe(201);
  const created = await request.post(`/api/clients?entityId=${ACME}`, { data: { name: clientName, payerNames: [], contactNotes: null } });
  expect(created.ok()).toBe(true);
  const client = (await created.json()) as { id: string };
  const start = isoDay(-60);
  const drafted = await request.post(`/api/clients/${client.id}/contracts?entityId=${ACME}`, {
    data: { title: contractTitle, startDate: start, endDate: isoDay(20), terms: { kind: 'Retainer', amountCents: 120_000, every: 'Monthly', dueDay: 1 } },
  });
  expect(drafted.ok(), await drafted.text()).toBe(true);
  const contract = (await drafted.json()) as { id: string };
  expect((await request.post(`/api/clients/contracts/${contract.id}/sign?entityId=${ACME}`, { data: { signedOn: start } })).ok()).toBe(true);

  await page.goto('/home');
  await switchPlayer(page, 'Acme LLC');
  await page.goto('/worlds');
  await expect(page.getByRole('region', { name: 'Clients' })).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: `Open ${clientName}` }).click();

  // The client's requirements: a COI due in 12 days, linked to the document, and a safety plan due in 45.
  const requirements = page.getByRole('region', { name: `Requirements of ${clientName}` });
  await expect(requirements).toHaveAttribute('aria-busy', 'false');
  await requirements.getByRole('button', { name: '+ ADD REQUIREMENT' }).click();
  const add = requirements.getByRole('form', { name: 'Add a requirement' });
  await add.getByRole('combobox', { name: 'Document', exact: true }).selectOption({ label: 'Certificate of insurance' });
  await add.getByLabel('Renew by').fill(isoDay(12));
  await add.getByLabel('Repeats').selectOption({ label: 'Yearly' });
  await add.getByLabel(/Linked document/).selectOption({ label: coiTitle });
  await add.getByRole('button', { name: 'SAVE' }).click();
  await expect(requirements.getByTestId('requirements-notice')).toHaveText('Added Certificate of insurance.');

  await requirements.getByRole('button', { name: '+ ADD REQUIREMENT' }).click();
  await add.getByRole('combobox', { name: 'Document', exact: true }).selectOption({ label: 'Other' });
  await add.getByLabel(/^Name/).fill('Sample safety plan');
  await add.getByLabel('Renew by').fill(isoDay(45));
  await add.getByLabel('Repeats').selectOption({ label: 'Once' });
  await add.getByRole('button', { name: 'SAVE' }).click();
  await expect(requirements.getByTestId('requirements-notice')).toHaveText('Added Sample safety plan.');

  const coiRow = requirements.getByTestId('requirement-row').filter({ hasText: 'Certificate of insurance' });
  const planRow = requirements.getByTestId('requirement-row').filter({ hasText: 'Sample safety plan' });
  await expect(requirements.getByTestId('requirement-name')).toHaveText(['Certificate of insurance', 'Sample safety plan']);
  await expect(coiRow.getByTestId('requirement-status')).toHaveText('12 days left');
  await expect(coiRow.getByTestId('requirement-document')).toHaveText(coiTitle);
  await expect(coiRow.getByTestId('requirement-renew-by')).toHaveText(shortYear(isoDay(12)));
  await expect(planRow.getByTestId('requirement-status')).toHaveText('45 days left');
  await expect(requirements.getByTestId('requirement-on-levels')).toHaveCount(0);
  expect(await overflows(page)).toEqual([]);

  // Levels: check now asks Worlds too.
  await page.goto('/levels');
  const table = page.getByRole('region', { name: 'Deadlines' });
  await expect(table).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: 'Check Inventory, Lives and Worlds now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText(/^Added \d+ levels? from Inventory, Lives and Worlds/);
  await expect(table).toHaveAttribute('aria-busy', 'false');

  const coiLevel = table.getByRole('row').filter({ hasText: `Certificate of insurance for ${clientName}` });
  const renewLevel = table.getByRole('row').filter({ hasText: `Renew ${clientName}: ${contractTitle}` });
  await expect(coiLevel).toHaveCount(1);
  await expect(renewLevel).toHaveCount(1);
  await expect(coiLevel.getByTestId('deadline-source')).toHaveText('from Worlds');
  await expect(coiLevel).toContainText('Client requirement');
  await expect(coiLevel.getByTestId('days-left')).toHaveText('12 days left');
  await expect(renewLevel.getByTestId('deadline-source')).toHaveText('from Worlds');
  await expect(renewLevel).toContainText('Renewal');
  await expect(renewLevel.getByTestId('days-left')).toHaveText('20 days left');
  // Not due within 30 days: no level yet.
  await expect(table.getByRole('row').filter({ hasText: `Sample safety plan for ${clientName}` })).toHaveCount(0);

  // Again: nothing new, still one of each.
  await page.getByRole('button', { name: 'Check Inventory, Lives and Worlds now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText('Nothing new from Inventory, Lives and Worlds.');
  await expect(coiLevel).toHaveCount(1);
  await expect(renewLevel).toHaveCount(1);

  // Plain words.
  await page.getByLabel('Arcade mode').uncheck();
  await expect(coiLevel.getByTestId('deadline-source')).toHaveText('from Clients');
  await expect(page.getByRole('button', { name: 'Check Documents, Subscriptions and Clients now' })).toBeVisible();
  await page.getByLabel('Arcade mode').check();

  // Done and deleted, they do not come back.
  await coiLevel.getByRole('button', { name: `Done Certificate of insurance for ${clientName}` }).click();
  await table.getByRole('button', { name: 'Yes, done' }).click();
  await expect(coiLevel).toHaveCount(0);
  await renewLevel.getByRole('button', { name: `Delete Renew ${clientName}: ${contractTitle}` }).click();
  await table.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(renewLevel).toHaveCount(0);
  await page.getByRole('button', { name: 'Check Inventory, Lives and Worlds now' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText('Nothing new from Inventory, Lives and Worlds.');
  await expect(coiLevel).toHaveCount(0);
  await expect(renewLevel).toHaveCount(0);

  // Back on the client: the COI is on Levels; renewed, it is due a year on and not on Levels until that comes near.
  await page.goto('/worlds');
  await page.getByRole('button', { name: `Open ${clientName}` }).click();
  await expect(requirements).toHaveAttribute('aria-busy', 'false');
  await expect(coiRow.getByTestId('requirement-on-levels')).toHaveText('On Levels');
  await expect(planRow.getByTestId('requirement-on-levels')).toHaveCount(0);
  await coiRow.getByRole('button', { name: 'Renewed Certificate of insurance' }).click();
  const renew = requirements.getByRole('form', { name: 'Renewed Certificate of insurance' });
  await expect(renew.getByLabel('Next renew by')).toHaveValue(yearOn(isoDay(12)));
  await renew.getByRole('button', { name: 'Yes, renewed' }).click();
  await expect(requirements.getByTestId('requirements-notice')).toHaveText(`Certificate of insurance renewed: next due ${shortYear(yearOn(isoDay(12)))}.`);
  await expect(coiRow.getByTestId('requirement-on-levels')).toHaveCount(0);
  await expect(coiRow.getByTestId('requirement-document')).toHaveText(coiTitle);

  // Deleted, with a question first.
  await planRow.getByRole('button', { name: 'Delete Sample safety plan' }).click();
  await planRow.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(requirements.getByTestId('requirements-notice')).toHaveText('Deleted Sample safety plan.');
  await expect(requirements.getByTestId('requirement-name')).toHaveText(['Certificate of insurance']);

  // Another player has none of this.
  await switchPlayer(page, 'Personal');
  await page.goto('/levels');
  await expect(table).toHaveAttribute('aria-busy', 'false');
  await expect(table.getByRole('row').filter({ hasText: clientName })).toHaveCount(0);

  // Tidy for the other tests: end the contract.
  expect((await request.post(`/api/clients/contracts/${contract.id}/end?entityId=${ACME}`, { data: { endedOn: start, reason: 'Test done' } })).ok()).toBe(true);
});
