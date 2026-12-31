import { expect, test } from '@playwright/test';
import { startInArcadeMode } from './arcade-mode';
import { clearOfMidnight, isoDay } from './days';
import { firstOfMonthIso, setUpDepositToMatch } from './matching';
import { overflows } from './tables';

// Worlds (#40): a deposit imported into the ledger is suggested against the client's expected payment (exact amount, payer
// name, near the due date). Confirming it marks the payment received; unmatching puts it back; a payment can be matched to
// a chosen deposit by hand, in part; a rejected suggestion is not shown again. Made-up names only.

startInArcadeMode();
clearOfMidnight();

const usd = (cents: number) => `$${(cents / 100).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
const monthYear = (iso: string) => {
  const [y, m] = iso.split('-').map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString('en-US', { month: 'long', year: 'numeric' });
};
const shortYear = (iso: string) => {
  const [y, m, d] = iso.split('-').map(Number);
  return new Date(y, m - 1, d).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });
};

test('confirm a suggested match, unmatch it, match a deposit by hand in part, and reject a suggestion', async ({ page }) => {
  const s = await setUpDepositToMatch(page.request);
  const thisMonth = `Retainer for ${monthYear(firstOfMonthIso(0))}`;
  const lastMonth = `Retainer for ${monthYear(firstOfMonthIso(-1))}`;

  await page.goto('/worlds');
  await expect(page.getByRole('region', { name: 'Clients' })).toHaveAttribute('aria-busy', 'false');
  await page.getByRole('button', { name: 'MATCH PAYMENTS' }).click();
  const matching = page.getByRole('region', { name: 'Match payments' });
  const suggestion = matching.getByTestId('suggestion-row').filter({ hasText: s.clientName }).filter({ hasText: thisMonth });

  // The deposit reaches Worlds a moment after the import: reload until it is there.
  await expect(async () => {
    await matching.getByRole('button', { name: 'Reload suggested matches' }).click();
    await expect(matching).toHaveAttribute('aria-busy', 'false');
    await expect(suggestion).toHaveCount(1, { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await expect(suggestion.getByTestId('suggestion-reason')).toContainText(['Exact amount', `Payer name "${s.payer}" in the description`]);
  await expect(suggestion.getByTestId('suggestion-amount')).toHaveText(usd(s.amountCents));
  await expect(suggestion.getByTestId('suggestion-score')).toHaveText(/Score \d+/);
  // The half-amount deposit has no name on it and no exact amount: not suggested.
  await expect(matching.getByTestId('suggestion-deposit').filter({ hasText: s.other })).toHaveCount(0);
  expect(await overflows(page)).toEqual([]);

  // Confirm asks first; No calls it off.
  const confirm = suggestion.getByRole('button', { name: `Confirm ${s.deposit} as ${thisMonth}` });
  await confirm.click();
  await suggestion.getByRole('button', { name: 'No' }).click();
  await expect(confirm).toBeVisible();
  await confirm.click();
  await expect(suggestion).toContainText('Pays it in full?');
  await suggestion.getByRole('button', { name: 'Yes, confirm' }).click();
  await expect(matching.getByTestId('match-notice')).toHaveText(`Matched ${s.deposit} (${usd(s.amountCents)}) to ${thisMonth}.`);
  await expect(matching.getByTestId('suggestion-row').filter({ hasText: s.clientName })).toHaveCount(0);

  // The contract's payments show it received, from that deposit.
  await page.getByRole('button', { name: `Open ${s.clientName}` }).click();
  await page.getByRole('button', { name: `Expected payments of ${s.title}` }).click();
  const payments = page.getByRole('region', { name: `Expected payments of ${s.title}` });
  await expect(payments).toHaveAttribute('aria-busy', 'false');
  const current = payments.getByTestId('payment-row').filter({ hasText: thisMonth });
  await expect(current.getByTestId('payment-status')).toHaveText('Received');
  await expect(current.getByTestId('payment-received')).toHaveText(`Received ${usd(s.amountCents)} on ${shortYear(isoDay())}`);
  await expect(current.getByTestId('payment-match')).toHaveText(`Paid: ${s.deposit}, ${usd(s.amountCents)} on ${shortYear(isoDay())}`);
  await expect(current.getByRole('button', { name: `Match a deposit to ${thisMonth}` })).toHaveCount(0);
  expect(await overflows(page)).toEqual([]);

  // Unmatch, after asking: expected again.
  await current.getByRole('button', { name: `Unmatch ${s.deposit} from ${thisMonth}` }).click();
  const unmatch = page.getByRole('form', { name: `Unmatch ${s.deposit} from ${thisMonth}` });
  await unmatch.getByRole('button', { name: 'Yes, unmatch' }).click();
  await expect(unmatch).toBeHidden();
  await expect(page.getByTestId('worlds-notice')).toHaveText(`Unmatched ${s.deposit} from ${thisMonth}.`);
  await expect(current.getByTestId('payment-status')).toHaveText(/Expected|Overdue/);
  await expect(current.getByTestId('payment-received')).toHaveCount(0);

  // Last month's, matched by hand to the half-amount deposit as part of it: the rest stays expected.
  const previous = payments.getByTestId('payment-row').filter({ hasText: lastMonth });
  await previous.getByRole('button', { name: `Match a deposit to ${lastMonth}` }).click();
  const manual = page.getByRole('form', { name: `Match a deposit to ${lastMonth}` });
  const half = s.amountCents / 2;
  await manual.getByLabel('Deposit').selectOption({ label: `${shortYear(isoDay())} · ${s.other} · ${usd(half)}` });
  await manual.getByLabel('Part payment (the rest stays expected)').check();
  await manual.getByRole('button', { name: 'Yes, match' }).click();
  await expect(manual).toBeHidden();
  await expect(page.getByTestId('worlds-notice')).toHaveText(`Matched ${s.other} (${usd(half)}) to ${lastMonth} as part of it.`);
  await expect(previous.getByTestId('payment-status')).toHaveText('Overdue');
  await expect(previous.getByTestId('payment-received')).toHaveText(`Part received ${usd(half)}, ${usd(s.amountCents - half)} to go`);

  // The unmatched deposit is suggested again; rejected, it is not shown for that payment again.
  await matching.getByRole('button', { name: 'Reload suggested matches' }).click();
  await expect(matching).toHaveAttribute('aria-busy', 'false');
  await expect(suggestion).toHaveCount(1);
  await suggestion.getByRole('button', { name: `Reject ${s.deposit} as ${thisMonth}` }).click();
  await suggestion.getByRole('button', { name: 'Yes, reject' }).click();
  await expect(matching.getByTestId('match-notice')).toHaveText(`${s.deposit} (${usd(s.amountCents)}) is not ${thisMonth}.`);
  await expect(suggestion).toHaveCount(0);
  await matching.getByRole('button', { name: 'Reload suggested matches' }).click();
  await expect(matching).toHaveAttribute('aria-busy', 'false');
  await expect(suggestion).toHaveCount(0);
  expect(await overflows(page)).toEqual([]);
});
