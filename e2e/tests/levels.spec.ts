import { expect, test } from '@playwright/test';

// Levels (#31): deadlines per player with recurrence. Done or skipped, a repeating one comes back as its next occurrence.

function isoDay(daysFromToday: number): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

test('add a monthly deadline, mark it done and get the next one at month end', async ({ page }) => {
  const title = `E2E Sales tax ${Date.now()}`;
  await page.goto('/levels');
  await expect(page.getByRole('heading', { level: 2 })).toHaveText(/LEVELS|DEADLINES/);
  await expect(page.getByText(/for Acme LLC, soonest first\./)).toBeVisible();

  const table = page.getByRole('region', { name: 'Deadlines' });
  await expect(table).toHaveAttribute('aria-busy', 'false');
  const rows = table.getByRole('row').filter({ hasText: title });

  await page.getByRole('button', { name: /NEW LEVEL|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a deadline' });
  // The title is checked before anything is sent.
  await form.getByRole('button', { name: 'SAVE' }).click();
  await expect(form.getByRole('alert')).toContainText('Fill in the title');
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Kind').selectOption({ label: 'Filing' });
  await form.getByLabel('Due').fill('2027-01-31');
  await form.getByLabel('Repeats').selectOption('Monthly');
  await form.getByLabel('Notes').fill('Sample state return');
  await form.getByRole('button', { name: 'SAVE' }).click();

  await expect(form).toBeHidden();
  await expect(rows).toHaveCount(1);
  await expect(rows).toContainText('Jan 31, 2027');
  await expect(rows).toContainText('Monthly');
  await expect(rows).toContainText('Sample state return');
  await expect(rows.getByTestId('days-left')).toHaveText(/days? left|Due today|overdue/);

  // Done asks first; "No" leaves it open.
  await rows.getByRole('button', { name: `Done ${title}` }).click();
  await rows.getByRole('button', { name: 'No' }).click();
  await expect(rows).toContainText('Jan 31, 2027');

  await rows.getByRole('button', { name: `Done ${title}` }).click();
  await rows.getByRole('button', { name: 'Yes, done' }).click();
  await expect(page.getByTestId('levels-notice')).toContainText('Next one due Feb 28, 2027');
  await expect(rows).toHaveCount(1);
  await expect(rows).toContainText('Feb 28, 2027');

  // The finished one is under Done, with the day it was done.
  const which = page.getByRole('group', { name: 'Which deadlines' });
  await which.getByRole('button', { name: 'Done' }).click();
  await expect(page.getByRole('columnheader', { name: 'Done on' })).toBeVisible();
  await expect(rows).toHaveCount(1);
  await expect(rows).toContainText('Jan 31, 2027');
  await expect(rows.getByRole('button', { name: `Done ${title}` })).toHaveCount(0);

  // Clean up both.
  await rows.getByRole('button', { name: `Delete ${title}` }).click();
  await rows.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(rows).toHaveCount(0);
  await which.getByRole('button', { name: 'Open' }).click();
  await rows.getByRole('button', { name: `Delete ${title}` }).click();
  await rows.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(rows).toHaveCount(0);
});

test('a one-off deadline on the other player shows days left and can be skipped', async ({ page }) => {
  const title = `E2E Renew tags ${Date.now()}`;
  await page.goto('/levels');

  // Switch to the Personal player through the player picker.
  await page.getByRole('button', { name: /Switch player/ }).click();
  await page.getByRole('menuitemradio', { name: /Personal/ }).click();
  await expect(page.getByText(/for Personal, soonest first\./)).toBeVisible();

  const rows = page.getByRole('region', { name: 'Deadlines' }).getByRole('row').filter({ hasText: title });
  await page.getByRole('button', { name: /NEW LEVEL|ADD/ }).click();
  const form = page.getByRole('form', { name: 'Add a deadline' });
  await form.getByLabel('Title').fill(title);
  await form.getByLabel('Kind').selectOption({ label: 'Renewal' });
  await form.getByLabel('Due').fill(isoDay(5));
  await form.getByRole('button', { name: 'SAVE' }).click();

  await expect(rows.getByTestId('days-left')).toHaveText('5 days left');
  await expect(rows).toContainText('Once');

  await rows.getByRole('button', { name: `Skip ${title}` }).click();
  await rows.getByRole('button', { name: 'Yes, skip' }).click();
  await expect(page.getByTestId('levels-notice')).toHaveText(`Skipped: ${title}.`);
  await expect(rows).toHaveCount(0);

  await page.getByRole('group', { name: 'Which deadlines' }).getByRole('button', { name: 'Skipped' }).click();
  await expect(rows).toHaveCount(1);
  await rows.getByRole('button', { name: `Delete ${title}` }).click();
  await rows.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(rows).toHaveCount(0);
});
