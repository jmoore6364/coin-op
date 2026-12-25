import { masked, parseLast4 } from './accounts';

describe('account helpers', () => {
  it('accepts exactly four digits', () => {
    expect(parseLast4('1234')).toBe('1234');
    expect(parseLast4(' 0042 ')).toBe('0042');
  });

  it('refuses a full number instead of keeping part of it', () => {
    for (const bad of ['', '123', '12345', '4111111111111111', '12a4', '12 34']) {
      expect(parseLast4(bad)).toBeNull();
    }
  });

  it('shows only the last four', () => {
    expect(masked('1234')).toBe('•••• 1234');
  });
});
