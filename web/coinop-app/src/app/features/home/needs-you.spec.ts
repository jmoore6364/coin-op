import { charge, deadline, life, receipt, vaultDoc } from '../../testing/needs-you-fixtures';
import { failureNotes, fromChargesWaiting, fromDeadlines, fromDocuments, fromLives, fromReceipts, sortItems, thisWeek } from './needs-you';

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
