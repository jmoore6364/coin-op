import { expect, type APIRequestContext } from '@playwright/test';
import { isoDay } from './days';

// Worlds payment matching (#40): set-up through the API for the specs that need a deposit waiting to be matched. A client
// with a payer name and a monthly retainer due on the 1st (signed from last month), and a checking account whose
// imported statement has a deposit of the retainer's amount from that payer today. Made-up names only.

export const ACME = '0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01';

/** Letters, not digits: imports mask long digit runs in descriptions, and the payer name must survive that. */
export function letters(n: number): string {
  return String(n).replace(/\d/g, (d) => 'ABCDEFGHIJ'[Number(d)]);
}

/** The first of the month, `months` from this one, by the local calendar, as YYYY-MM-DD. */
export function firstOfMonthIso(months: number): string {
  const now = new Date();
  const d = new Date(now.getFullYear(), now.getMonth() + months, 1);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-01`;
}

export interface DepositToMatch {
  clientName: string;
  payer: string;
  title: string;
  amountCents: number;
  /** The deposit from the payer, of the retainer's amount. */
  deposit: string;
  /** A second deposit for half the amount, with no name on it: matched by hand. */
  other: string;
}

export async function setUpDepositToMatch(request: APIRequestContext, stamp = Date.now()): Promise<DepositToMatch> {
  const tag = letters(stamp);
  const payer = `SAMPLE PAYER ${tag}`;
  const clientName = `Sample Client ${stamp}`;
  const title = `Matched retainer ${tag}`;
  const amountCents = 100_000 + (stamp % 89_999) * 2; // even, so half of it is whole cents
  const start = firstOfMonthIso(-1);

  const created = await request.post(`/api/clients?entityId=${ACME}`, { data: { name: clientName, payerNames: [payer], contactNotes: null } });
  expect(created.ok()).toBe(true);
  const client = (await created.json()) as { id: string };
  const drafted = await request.post(`/api/clients/${client.id}/contracts?entityId=${ACME}`, {
    data: { title, startDate: start, endDate: null, terms: { kind: 'Retainer', amountCents, every: 'Monthly', dueDay: 1 } },
  });
  expect(drafted.ok()).toBe(true);
  const contract = (await drafted.json()) as { id: string };
  expect((await request.post(`/api/clients/contracts/${contract.id}/sign?entityId=${ACME}`, { data: { signedOn: start } })).ok()).toBe(true);

  const account = await request.post('/api/ledger/accounts', {
    data: { entityId: ACME, details: { name: `Matching ${stamp}`, kind: 'Checking', institution: 'Sample Bank', last4: String(stamp % 10_000).padStart(4, '0') } },
  });
  expect(account.ok()).toBe(true);
  const accountId = ((await account.json()) as { id: string }).id;
  const presets = (await (await request.get('/api/ledger/statement-presets')).json()) as { id: string; mapping: Record<string, unknown> }[];
  const csv = { ...presets.find((p) => p.id === 'signed-amount')!.mapping, dateFormat: 'yyyy-MM-dd' };
  const deposit = `ACH ${payer}`;
  const other = `WIRE ${tag}`;
  const dollars = (c: number) => `${Math.floor(c / 100)}.${String(c % 100).padStart(2, '0')}`;
  const content = ['Date,Description,Amount', `${isoDay()},${deposit},${dollars(amountCents)}`, `${isoDay()},${other},${dollars(amountCents / 2)}`].join('\n');
  const imported = await request.post(`/api/ledger/accounts/${accountId}/statements`, { data: { fileName: 'statement.csv', content, format: null, csv } });
  expect(imported.ok(), await imported.text()).toBe(true);
  return { clientName, payer, title, amountCents, deposit, other };
}
