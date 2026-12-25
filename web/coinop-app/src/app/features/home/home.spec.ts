import { monthOptions, renewsLabel, thisMonth } from './home';

describe('home helpers', () => {
  it('names this month in local time', () => {
    expect(thisMonth(new Date(2026, 0, 31, 23, 59))).toBe('2026-01');
    expect(thisMonth(new Date(2026, 11, 1))).toBe('2026-12');
  });

  it('lists this month and the months with activity, newest first, once each', () => {
    expect(monthOptions('2026-12', ['2026-11', '2026-12', '2027-01', '2025-03'])).toEqual(['2027-01', '2026-12', '2026-11', '2025-03']);
    expect(monthOptions('2026-12', [])).toEqual(['2026-12']);
  });

  it('says when a life renews', () => {
    expect(renewsLabel(0)).toBe('today');
    expect(renewsLabel(1)).toBe('tomorrow');
    expect(renewsLabel(7)).toBe('in 7 days');
  });
});
