import { centsToInput, formatCents, formatDay, parseDollars } from './money';

describe('money helpers', () => {
  it('parses dollar amounts into whole cents', () => {
    expect(parseDollars('12')).toBe(1200);
    expect(parseDollars('12.5')).toBe(1250);
    expect(parseDollars('0.07')).toBe(7);
    expect(parseDollars(' $1,234.56 ')).toBe(123456);
    expect(parseDollars('19.99')).toBe(1999); // no 1998.9999 float drift
  });

  it('rejects text that is not an amount', () => {
    for (const bad of ['', 'abc', '-5', '1.234', '12,34', '1,2345']) {
      expect(parseDollars(bad)).toBeNull();
    }
  });

  it('round-trips cents through the edit field', () => {
    expect(centsToInput(1999)).toBe('19.99');
    expect(centsToInput(500)).toBe('5.00');
    expect(parseDollars(centsToInput(7))).toBe(7);
  });

  it('formats cents as US dollars', () => {
    expect(formatCents(123456)).toBe('$1,234.56');
  });

  it('formats an ISO day without shifting it a day back', () => {
    expect(formatDay('2027-01-15')).toBe('Jan 15, 2027');
    expect(formatDay(null)).toBe('—');
  });
});
