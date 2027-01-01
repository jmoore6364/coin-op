import { calendarEntry } from '../../testing/needs-you-fixtures';
import { CALENDAR_KIND_LABEL, daysLeftWords, daysOverdueLabel, endedAgoWords, endsWords, groupByMonth, overdueLabel, percent, receivedOfLabel } from './progress';

describe('Worlds progress helpers (#41)', () => {
  it('fills the bar with received out of expected, from 0 to 100', () => {
    expect(percent(140000, 300000)).toBe(47);
    expect(percent(0, 300000)).toBe(0);
    expect(percent(300000, 300000)).toBe(100);
    expect(percent(330000, 300000)).toBe(100);
    expect(percent(5000, 0)).toBe(0);
    expect(percent(5000, null)).toBe(0);
  });

  it('puts the figures in words', () => {
    expect(receivedOfLabel(140000, 300000)).toBe('$1,400.00 of $3,000.00 received');
    expect(receivedOfLabel(0, 100000, true)).toBe('$0.00 of est. $1,000.00 received');
    expect(receivedOfLabel(0, 0)).toBe('Nothing expected yet');
    expect(overdueLabel(0, 0)).toBe('');
    expect(overdueLabel(2, 160000)).toBe('2 overdue, $1,600.00 past due');
    expect(daysOverdueLabel(1)).toBe('1 day overdue');
    expect(daysOverdueLabel(9)).toBe('9 days overdue');
    expect(daysLeftWords(0)).toBe('today');
    expect(daysLeftWords(1)).toBe('tomorrow');
    expect(daysLeftWords(21)).toBe('in 21 days');
    expect(endsWords(0)).toBe('ends today');
    expect(endsWords(1)).toBe('ends tomorrow');
    expect(endsWords(5)).toBe('ends in 5 days');
  });

  it('says how long ago a lapsed contract ended', () => {
    expect(daysLeftWords(-1)).toBe('ended yesterday');
    expect(daysLeftWords(-12)).toBe('ended 12 days ago');
    expect(endedAgoWords(-768)).toBe('ended 768 days ago');
    expect(CALENDAR_KIND_LABEL.ContractLapsed).toBe('Past its end date');
  });

  it('puts contracts past their end date first, in a group of their own', () => {
    const months = groupByMonth([
      calendarEntry('a', 21, { date: '2027-03-31' }),
      calendarEntry('old', -400, { date: '2025-12-01', kind: 'ContractLapsed' }),
      calendarEntry('late', -5, { date: '2027-03-05', kind: 'ContractLapsed' }),
    ]);
    expect(months.map((m) => [m.key, m.label, m.entries.map((e) => e.contractId)])).toEqual([
      ['lapsed', 'Past their end date', ['old', 'late']],
      ['2027-03', 'March 2027', ['a']],
    ]);
  });

  it('groups calendar entries by month, in date order, leaving empty months out', () => {
    const months = groupByMonth([
      calendarEntry('b', 40, { date: '2027-06-01' }),
      calendarEntry('a', 21, { date: '2027-03-31' }),
      calendarEntry('c', 22, { date: '2027-03-31', kind: 'MilestoneDue', label: 'Launch' }),
      calendarEntry('d', 400, { date: '2028-03-10' }),
    ]);
    expect(months.map((m) => [m.key, m.label, m.entries.map((e) => e.contractId)])).toEqual([
      ['2027-03', 'March 2027', ['a', 'c']],
      ['2027-06', 'June 2027', ['b']],
      ['2028-03', 'March 2028', ['d']],
    ]);
    expect(groupByMonth([])).toEqual([]);
  });
});
