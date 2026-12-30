import { expect, test } from '@playwright/test';

// Levels (#32): reminder badges 14 and 3 days out, the on-time streak, and the Boss level with its countdown.

function isoDay(daysFromToday: number): string {
  const d = new Date();
  d.setDate(d.getDate() + daysFromToday);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

test('reminders, the streak and choosing the Boss level', async ({ page }) => {
  const stamp = Date.now();
  const filing = `E2E Annual filing ${stamp}`;
  const task = `E2E Send packet ${stamp}`;
  await page.goto('/levels');
  await expect(page.getByText(/for Acme LLC, soonest first\./)).toBeVisible();

  const table = page.getByRole('region', { name: 'Deadlines' });
  await expect(table).toHaveAttribute('aria-busy', 'false');
  const boss = page.getByTestId('boss-card');
  await expect(boss).toHaveAttribute('aria-busy', 'false');
  const streak = page.getByTestId('streak');
  await expect(streak).toHaveText(/^\d+$/);
  const before = Number(await streak.textContent());

  async function add(title: string, kind: string, due: string) {
    await page.getByRole('button', { name: /NEW LEVEL|ADD/ }).click();
    const form = page.getByRole('form', { name: 'Add a deadline' });
    await form.getByLabel('Title').fill(title);
    await form.getByLabel('Kind').selectOption({ label: kind });
    await form.getByLabel('Due').fill(due);
    await form.getByRole('button', { name: 'SAVE' }).click();
    await expect(form).toBeHidden();
  }

  await add(filing, 'Filing', isoDay(10));
  await add(task, 'Task', isoDay(1));
  const filingRow = table.getByRole('row').filter({ hasText: filing });
  const taskRow = table.getByRole('row').filter({ hasText: task });

  // 14 days out is a quiet badge, 3 days out a critical one.
  await expect(filingRow.getByTestId('reminder')).toHaveText('14-day reminder');
  await expect(filingRow.getByTestId('reminder')).toHaveClass(/pill-idle/);
  await expect(taskRow.getByTestId('reminder')).toHaveText('3-day reminder');
  await expect(taskRow.getByTestId('reminder')).toHaveClass(/pill-crit/);

  // With none chosen, the Boss is the next open filing.
  await expect(boss.getByTestId('boss-title')).toHaveText(filing);
  await expect(boss.getByTestId('boss-source')).toHaveText('the next filing, until you choose one');
  await expect(boss.getByTestId('boss-countdown')).toHaveText(/^1[01] days$/);
  await expect(filingRow.getByTestId('boss-pill')).toBeVisible();

  // Choose the task: under 2 days, the countdown shows hours.
  await taskRow.getByRole('button', { name: /^(Make .* the Boss|Mark .* as the biggest)$/ }).click();
  await expect(boss.getByTestId('boss-title')).toHaveText(task);
  await expect(boss.getByTestId('boss-source')).toHaveText('chosen by you');
  await expect(boss.getByTestId('boss-countdown')).toHaveText(/^1 day \d+ hours?$/);
  await expect(taskRow.getByTestId('boss-pill')).toBeVisible();
  await expect(filingRow.getByTestId('boss-pill')).toHaveCount(0);

  // Done on time: the streak goes up by one.
  await filingRow.getByRole('button', { name: `Done ${filing}` }).click();
  await filingRow.getByRole('button', { name: 'Yes, done' }).click();
  await expect(filingRow).toHaveCount(0);
  await expect(streak).toHaveText(String(before + 1));

  // Unmark it from the card.
  await boss.getByRole('button', { name: `Unmark ${task}` }).click();
  await expect(boss.getByRole('button', { name: `Unmark ${task}` })).toHaveCount(0);
  await expect(taskRow.getByRole('button', { name: /^(Make .* the Boss|Mark .* as the biggest)$/ })).toBeVisible();

  // Clean up both.
  await taskRow.getByRole('button', { name: `Delete ${task}` }).click();
  await taskRow.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(taskRow).toHaveCount(0);
  const which = page.getByRole('group', { name: 'Which deadlines' });
  await which.getByRole('button', { name: 'Done' }).click();
  await filingRow.getByRole('button', { name: `Delete ${filing}` }).click();
  await filingRow.getByRole('button', { name: 'Yes, delete' }).click();
  await expect(filingRow).toHaveCount(0);
});
