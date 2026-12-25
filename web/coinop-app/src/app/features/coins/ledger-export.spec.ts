import { exportParams, fileNameFrom, previousMonth } from './ledger-export';

describe('ledger export helpers', () => {
  it('starts on the month before today', () => {
    expect(previousMonth('2026-03-14')).toBe('2026-02');
    expect(previousMonth('2026-01-02')).toBe('2025-12');
    expect(previousMonth('2026-11-30')).toBe('2026-10');
  });

  it('asks for a month or a whole range', () => {
    expect(exportParams('e', 'month', '2026-03', '', '')).toEqual({ entityId: 'e', month: '2026-03' });
    expect(exportParams('e', 'month', '', '', '')).toEqual({ error: 'Pick a month to export.' });
    expect(exportParams('e', 'range', '2026-03', '2026-01-01', '2026-12-31')).toEqual({ entityId: 'e', from: '2026-01-01', to: '2026-12-31' });
    expect(exportParams('e', 'range', '', '2026-01-01', '')).toEqual({ error: 'Enter the first and last day to export.' });
    expect(exportParams('e', 'range', '', '2026-02-01', '2026-01-31')).toEqual({ error: 'The last day comes before the first.' });
  });

  it('reads the file name the API gave', () => {
    expect(fileNameFrom("attachment; filename=Acme-LLC-2026-03.csv; filename*=UTF-8''Acme-LLC-2026-03.csv", 'x.csv')).toBe('Acme-LLC-2026-03.csv');
    expect(fileNameFrom('attachment; filename="Personal-2026-03.csv"', 'x.csv')).toBe('Personal-2026-03.csv');
    expect(fileNameFrom(null, 'x.csv')).toBe('x.csv');
  });
});
