import { calendar, calendarEntry, charge, clientProgress, deadline, life, overdue, receipt, vaultDoc } from '../../testing/needs-you-fixtures';
import {
  failureNotes,
  fromChargesWaiting,
  fromContractsEnding,
  fromDeadlines,
  fromDocuments,
  fromDocumentsToReview,
  fromLives,
  fromOverduePayments,
  fromReceipts,
  sortItems,
  thisWeek,
} from './needs-you';

const ACME = { id: 'b', name: 'Acme LLC' };
const PERSONAL = { id: 'p', name: 'Personal' };

describe('needs you this week', () => {
  it('counts the next 7 days and anything overdue as this week', () => {
    expect(thisWeek(-30)).toBe(true);
    expect(thisWeek(0)).toBe(true);
    expect(thisWeek(7)).toBe(true);
    expect(thisWeek(8)).toBe(false);
    expect(thisWeek(null)).toBe(false);
  });

  it('takes open deadlines due this week or overdue, Boss included', () => {
    const items = fromDeadlines(ACME, [
      deadline('a', 3),
      deadline('b', -2),
      deadline('c', 8),
      deadline('d', 1, { isBoss: true }),
      deadline('e', null, { status: 'Done' }),
      deadline('f', 2, { status: 'Skipped' }),
    ]);
    expect(items.map((i) => i.key)).toEqual(['levels:a', 'levels:b', 'levels:d']);
    expect(items[0]).toMatchObject({ entityId: 'b', entityName: 'Acme LLC', status: '3 days left', pill: 'pill-warn', path: '/levels' });
    expect(items[1]).toMatchObject({ status: '2 days overdue', pill: 'pill-crit' });
    expect(items[2].boss).toBe(true);
  });

  it('takes expired documents and ones expiring this week, not later', () => {
    const items = fromDocuments(PERSONAL, [vaultDoc('x', 'Expired', -3), vaultDoc('y', 'Expiring', 5), vaultDoc('z', 'Expiring', 12), vaultDoc('w', 'Current', null)]);
    expect(items.map((i) => [i.key, i.status, i.pill])).toEqual([
      ['inventory:x', 'expired', 'pill-crit'],
      ['inventory:y', 'expires in 5 days', 'pill-warn'],
    ]);
    expect(items[0]).toMatchObject({ entityName: 'Personal', path: '/inventory', amountCents: null });
  });

  it('counts documents waiting in the review queue as one item per player (#50)', () => {
    const waiting = { ...vaultDoc('r1', 'Current', null), intakeStatus: 'NeedsReview' as const };
    const filed = { ...vaultDoc('r2', 'Current', null), intakeStatus: 'Filed' as const };
    expect(fromDocumentsToReview(ACME, [filed, vaultDoc('w', 'Current', null)])).toEqual([]);
    expect(fromDocumentsToReview(ACME, [waiting, filed])[0]).toMatchObject({
      key: 'review:b',
      source: 'review',
      title: '1 document to review',
      status: 'waiting for you',
      days: null,
      path: '/review',
    });
    expect(fromDocumentsToReview(ACME, [waiting, { ...waiting, id: 'r3' }])[0].title).toBe('2 documents to review');
  });

  it('takes drained lives and lives renewing this week, each with its own price', () => {
    const items = fromLives(PERSONAL, [life('g', true, null), life('m', false, 3, 999), life('n', false, 9), life('both', true, 0)], true);
    expect(items.map((i) => [i.key, i.status, i.days])).toEqual([
      ['lives:g', 'drained', null],
      ['lives:m', 'renews in 3 days', 3],
      ['lives:both', 'drained, renews today', 0],
    ]);
    expect(items[1].amountCents).toBe(999);
    expect(fromLives(PERSONAL, [life('g', true, null)], false)[0].status).toBe('unused 60+ days');
  });

  it('makes one item per player for receipts waiting in the review queue', () => {
    expect(fromReceipts(ACME, [receipt('1', 'Confirmed'), receipt('2', 'New')])).toEqual([]);
    const items = fromReceipts(ACME, [receipt('1', 'NeedsReview'), receipt('2', 'NeedsManualEntry'), receipt('3', 'Confirmed')]);
    expect(items).toHaveLength(1);
    expect(items[0]).toMatchObject({ title: '2 receipts to check', entityName: 'Acme LLC', path: '/receipts', amountCents: null });
    expect(fromReceipts(ACME, [receipt('1', 'NeedsReview')])[0].title).toBe('1 receipt to check');
  });

  it('makes one item per player for charges still waiting for a receipt, as a count only', () => {
    expect(fromChargesWaiting(ACME, { charges: [] })).toEqual([]);
    expect(fromChargesWaiting(ACME, { charges: [charge('1', true)] })).toEqual([]);
    const items = fromChargesWaiting(ACME, { charges: [charge('1'), charge('2'), charge('3', true)] });
    expect(items).toEqual([
      expect.objectContaining({
        key: 'receipt-charges:b', entityId: 'b', title: '2 charges waiting for a receipt', source: 'receipts', path: '/receipts', amountCents: null,
      }),
    ]);
    expect(fromChargesWaiting(PERSONAL, { charges: [charge('1')] })[0].title).toBe('1 charge waiting for a receipt');
  });

  it('takes every overdue expected payment, named with its client, with what is still to come', () => {
    const items = fromOverduePayments(ACME, [
      clientProgress('Sample Client', [overdue('e1', 'Retainer for November 2026', 30, 250000), overdue('e2', 'Hours Dec 1 – Dec 14, 2026', 1, 0, true)]),
      clientProgress('Sample Client Two', []),
    ]);
    expect(items.map((i) => [i.key, i.title, i.status, i.pill, i.days, i.amountCents])).toEqual([
      ['worlds:e1', 'Sample Client: Retainer for November 2026', '30 days overdue', 'pill-crit', -30, 250000],
      ['worlds:e2', 'Sample Client: Hours Dec 1 – Dec 14, 2026', '1 day overdue', 'pill-crit', -1, null],
    ]);
    expect(items[0]).toMatchObject({ entityId: 'b', entityName: 'Acme LLC', source: 'worlds', path: '/worlds' });
  });

  it('takes contracts ending in the next 7 days, not later, and not milestones', () => {
    const items = fromContractsEnding(PERSONAL, calendar([
      calendarEntry('k0', 0),
      calendarEntry('k1', 1),
      calendarEntry('k7', 7),
      calendarEntry('k8', 8),
      calendarEntry('m1', 2, { kind: 'MilestoneDue', label: 'Launch', amountCents: 5000 }),
    ]));
    expect(items.map((i) => [i.key, i.title, i.status, i.days])).toEqual([
      ['worlds-ends:k0', 'Sample Client: Contract k0', 'ends today', 0],
      ['worlds-ends:k1', 'Sample Client: Contract k1', 'ends tomorrow', 1],
      ['worlds-ends:k7', 'Sample Client: Contract k7', 'ends in 7 days', 7],
    ]);
    expect(items[0]).toMatchObject({ entityName: 'Personal', source: 'worlds', pill: 'pill-warn', amountCents: null, path: '/worlds' });
  });

  it('takes active contracts past their end date, however long ago, to renew or end', () => {
    const items = fromContractsEnding(PERSONAL, calendar([
      calendarEntry('old', -400, { kind: 'ContractLapsed', date: '2025-11-26' }),
      calendarEntry('late', -1, { kind: 'ContractLapsed', date: '2026-12-29' }),
      calendarEntry('k2', 2),
    ]));
    expect(items.map((i) => [i.key, i.title, i.status, i.pill, i.days])).toEqual([
      ['worlds-ends:old', 'Sample Client: Contract old', 'ended 400 days ago, renew or end it', 'pill-crit', -400],
      ['worlds-ends:late', 'Sample Client: Contract late', 'ended yesterday, renew or end it', 'pill-crit', -1],
      ['worlds-ends:k2', 'Sample Client: Contract k2', 'ends in 2 days', 'pill-warn', 2],
    ]);
  });

  it('sorts overdue first, then soonest, undated last, then by player', () => {
    const sorted = sortItems([
      ...fromReceipts(ACME, [receipt('1', 'NeedsReview')]),
      ...fromDeadlines(PERSONAL, [deadline('soon', 2)]),
      ...fromDeadlines(ACME, [deadline('soon', 2), deadline('late', -4)]),
      ...fromLives(ACME, [life('g', true, null)], true),
    ]);
    expect(sorted.map((i) => `${i.entityName}/${i.title}`)).toEqual([
      'Acme LLC/Level late',
      'Acme LLC/Level soon',
      'Personal/Level soon',
      'Acme LLC/1 receipt to check',
      'Acme LLC/Vendor g',
    ]);
  });

  it('notes each source that failed, naming its players', () => {
    const label = (s: string) => s.toUpperCase();
    expect(failureNotes([], label)).toEqual([]);
    expect(
      failureNotes(
        [
          { entityName: 'Acme LLC', source: 'lives' },
          { entityName: 'Personal', source: 'lives' },
          { entityName: 'Personal', source: 'levels' },
        ],
        label,
      ),
    ).toEqual(['Could not load LEVELS for Personal.', 'Could not load LIVES for Acme LLC and Personal.']);
  });
});
